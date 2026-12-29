using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Submission;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class SubmissionService : ISubmissionService
    {
        private readonly ApplicationDbContext _context;
        private readonly INotificationService _notificationService;
        private readonly IAuditLogService _auditLogService;
        private readonly ILogger<SubmissionService> _logger;

        public SubmissionService(
            ApplicationDbContext context,
            INotificationService notificationService,
            IAuditLogService auditLogService,
            ILogger<SubmissionService> logger)
        {
            _context = context;
            _notificationService = notificationService;
            _auditLogService = auditLogService;
            _logger = logger;
        }

        private async Task NotifySubmissionReceivedAsync(Team team, Round round, bool isUpdate)
        {
            var action = isUpdate ? "updated their submission" : "submitted their project";

            var adminIds = await _context.UserRoles
                .Join(_context.Roles.Where(r => r.Name == "Admin"),
                    ur => ur.RoleId, r => r.Id, (ur, r) => ur.UserId)
                .ToListAsync();

            await _notificationService.CreateForUsersAsync(
                adminIds,
                "New submission received",
                $"Team '{team.TeamName}' {action} for round '{round.RoundName}'. Assign judges to start grading.");

            var assignedJudgeIds = await _context.JudgeAssignments
                .Where(a => a.RoundId == round.RoundId && a.CategoryId == team.CategoryId)
                .Select(a => a.JudgeId)
                .ToListAsync();

            await _notificationService.CreateForUsersAsync(
                assignedJudgeIds,
                "New submission to grade",
                $"Team '{team.TeamName}' {action} for round '{round.RoundName}'. It is ready for evaluation.");
        }

        public async Task<ServiceResult> SubmitProjectAsync(Guid currentUserId, CreateSubmissionRequest request)
        {
            if (!string.IsNullOrWhiteSpace(request.RepositoryUrl))
            {
                var repoClean = request.RepositoryUrl.Trim().ToLowerInvariant();
                if (!repoClean.Contains("github.com/"))
                {
                    return ServiceResult.BadRequest("GitHub Repository URL must be a valid GitHub repository link (e.g., https://github.com/username/repository). Links from YouTube or other platforms are not permitted.");
                }
            }
            else
            {
                return ServiceResult.BadRequest("GitHub Repository URL is required.");
            }

            if (!string.IsNullOrWhiteSpace(request.SlideUrl))
            {
                var slideClean = request.SlideUrl.Trim().ToLowerInvariant();
                bool isSlideValid = slideClean.Contains("canva.com") ||
                                    slideClean.EndsWith(".pptx") || slideClean.Contains(".pptx?") ||
                                    slideClean.EndsWith(".ppt") || slideClean.Contains(".ppt?") ||
                                    slideClean.Contains("docs.google.com") || slideClean.Contains("drive.google.com") ||
                                    slideClean.EndsWith(".pdf") || slideClean.Contains(".pdf?") ||
                                    slideClean.Contains("onedrive.live.com") || slideClean.Contains("sharepoint.com") ||
                                    slideClean.Contains("powerpoint");

                if (!isSlideValid)
                {
                    return ServiceResult.BadRequest("Presentation / Report URL must be a Canva link, PowerPoint (.pptx / OneDrive) file, Google Slides / Drive, or PDF document.");
                }
            }
            else
            {
                return ServiceResult.BadRequest("Presentation / Report URL is required.");
            }

            Team? team = null;
            Round? round = null;
            var isUpdate = false;
            // The team too, or sending the form twice at once would leave it with two submissions.
            var result = await LockedTransaction.RunAsync(_context, _logger, EventLock.ToChangeTeam(request.TeamId), async () =>
            {
                (var outcome, team, round, isUpdate) = await TrySubmitAsync(currentUserId, request);
                return outcome;
            });

            if (result.Outcome == ServiceOutcome.Ok)
                await AfterCommit.NotifyAsync(_context, _logger, () => NotifySubmissionReceivedAsync(team!, round!, isUpdate));

            return result;
        }

        /// <summary>Checks the rules and saves. The caller commits and sends the notices.</summary>
        private async Task<(ServiceResult Result, Team? Team, Round? Round, bool IsUpdate)> TrySubmitAsync(
            Guid currentUserId, CreateSubmissionRequest request)
        {
            var team = await _context.Teams.FirstOrDefaultAsync(t => t.TeamId == request.TeamId);
            if (team == null)
                return Refused(ServiceResult.NotFound("Team not found."));

            if (team.LeaderId != currentUserId)
                return Refused(ServiceResult.Forbidden());

            var round = await _context.Rounds
                .Include(r => r.Event)
                .FirstOrDefaultAsync(r => r.RoundId == request.RoundId);
            if (round == null)
                return Refused(ServiceResult.NotFound("Round not found."));

            // Before the team's own status: a team eliminated by the closing should learn why.
            if (round.IsCompleted)
                return Refused(ServiceResult.BadRequest("This round is closed, so it no longer takes submissions."));

            var notOngoing = EventRules.RefuseUnlessOngoing(round.Event.Status);
            if (notOngoing != null)
                return Refused(notOngoing);

            if (team.Status != TeamStatus.Approved)
                return Refused(ServiceResult.BadRequest("Only approved teams can submit."));

            if (team.CurrentRoundId != request.RoundId)
                return Refused(ServiceResult.BadRequest("Team can only submit for its current round."));

            if (DateTime.UtcNow > round.SubmissionDeadline)
                return Refused(ServiceResult.BadRequest("Submission deadline has passed."));

            // Waits for a judge who is finalizing this submission, then sees that score.
            await _context.Database.ExecuteSqlAsync(
                $"""
                SELECT 1 FROM "Submissions"
                WHERE "TeamId" = {request.TeamId} AND "RoundId" = {request.RoundId} FOR NO KEY UPDATE
                """);
            var submission = await _context.Submissions
                .FirstOrDefaultAsync(s => s.TeamId == request.TeamId && s.RoundId == request.RoundId);
            var isUpdate = submission != null;

            // Possible when the deadline was moved after scoring began. The score belongs to what the judge saw.
            if (isUpdate && await _context.Scores.AnyAsync(s => s.IsLocked && s.SubmissionId == submission!.SubmissionId))
                return Refused(ServiceResult.Conflict(
                    "SubmissionScored", "A judge has already finalized a score for this project, so it can no longer change."));

            if (submission == null)
            {
                submission = new Submission { TeamId = request.TeamId, RoundId = request.RoundId };
                _context.Submissions.Add(submission);
            }
            else
            {
                // A judge who still has the earlier version open must reload before scoring.
                submission.Revision++;
            }

            submission.RepositoryUrl = request.RepositoryUrl;
            submission.DemoUrl = request.DemoUrl;
            submission.SlideUrl = request.SlideUrl;
            submission.SubmittedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            var subject = $"submission for team '{team.TeamName}' in round '{round.RoundName}'.";
            await _auditLogService.LogAsync(
                currentUserId,
                isUpdate ? "update_submission" : "create_submission",
                "Submission",
                submission.SubmissionId.ToString(),
                isUpdate ? $"Updated {subject}" : $"Created {subject}");

            return (ServiceResult.Ok(new
            {
                message = isUpdate ? "Submission updated successfully." : "Submission created successfully.",
                submission.SubmissionId
            }), team, round, isUpdate);

            static (ServiceResult, Team?, Round?, bool) Refused(ServiceResult reason) => (reason, null, null, false);
        }

        public async Task<ServiceResult> GetTeamSubmissionsAsync(Guid currentUserId, Guid teamId, bool isAdminOrJudge)
        {
            var team = await _context.Teams
                .Include(t => t.Members)
                .FirstOrDefaultAsync(t => t.TeamId == teamId);

            if (team == null)
                return ServiceResult.NotFound("Team not found.");

            var isMember = team.Members.Any(m => m.UserId == currentUserId);

            if (!isMember && !isAdminOrJudge)
                return ServiceResult.Forbidden();

            var submissions = await _context.Submissions
                .Include(s => s.Round)
                .Include(s => s.Scores.Where(sc => sc.IsLocked))
                    .ThenInclude(sc => sc.Criteria)
                .Include(s => s.Scores.Where(sc => sc.IsLocked))
                    .ThenInclude(sc => sc.Judge)
                .Where(s => s.TeamId == teamId)
                .OrderByDescending(s => s.SubmittedAt)
                .ToListAsync();

            var result = submissions.Select(s =>
            {
                // Teams only ever see finalized (locked) scores.
                var judges = s.Scores
                    .GroupBy(sc => sc.JudgeId)
                    .Select(g => new
                    {
                        judgeName = g.First().Judge?.FullName ?? "Judge",
                        totalScore = Math.Round(g.Sum(ScoreRules.WeightedMark), 2),
                        criteria = g.Select(sc => new
                        {
                            criteriaName = sc.Criteria?.CriteriaName ?? "",
                            sc.ScoreValue,
                            maxScore = sc.Criteria?.MaxScore ?? 0,
                            weight = sc.Criteria?.Weight ?? 0,
                            comment = sc.Comment
                        }).ToList()
                    })
                    .ToList();

                return new
                {
                    s.SubmissionId,
                    s.RepositoryUrl,
                    s.DemoUrl,
                    s.SlideUrl,
                    s.SubmittedAt,
                    round = new
                    {
                        s.Round!.RoundId,
                        s.Round.RoundName
                    },
                    evaluation = new
                    {
                        isScored = judges.Count > 0,
                        averageScore = Math.Round(ScoreRules.SubmissionScore(s), 2),
                        judges
                    }
                };
            }).ToList();

            return ServiceResult.Ok(result);
        }

        public async Task<ServiceResult> GetRoundSubmissionsAsync(Guid roundId)
        {
            var submissions = await _context.Submissions
                .Include(s => s.Team)
                    .ThenInclude(t => t.Category)
                .Where(s => s.RoundId == roundId)
                .Select(s => new
                {
                    s.SubmissionId,
                    s.RepositoryUrl,
                    s.DemoUrl,
                    s.SlideUrl,
                    s.SubmittedAt,
                    team = new
                    {
                        s.Team!.TeamId,
                        s.Team.TeamName,
                        category = s.Team.Category!.CategoryName
                    }
                })
                .ToListAsync();

            return ServiceResult.Ok(submissions);
        }

        public async Task<ServiceResult> GetScoringQueueAsync(Guid userId, bool isAdmin)
        {
            IQueryable<Submission> query = _context.Submissions;

            if (!isAdmin)
            {
                query = query.Where(s => _context.JudgeAssignments.Any(a =>
                    a.JudgeId == userId &&
                    a.RoundId == s.RoundId &&
                    a.CategoryId == s.Team!.CategoryId &&
                    (a.TeamId == null || a.TeamId == s.TeamId)));
            }

            var submissions = await query
                .Include(s => s.Team)
                    .ThenInclude(t => t.Category)
                .Include(s => s.Round)
                .ToListAsync();

            var submissionIds = submissions.Select(s => s.SubmissionId).ToList();

            // A draft for an earlier revision has to be given again, so it does not count as scored.
            var scoresQuery = _context.Scores
                .Where(s => submissionIds.Contains(s.SubmissionId) &&
                            (s.IsLocked || s.SubmissionRevision == s.Submission!.Revision));

            if (!isAdmin)
            {
                scoresQuery = scoresQuery.Where(s => s.JudgeId == userId);
            }

            var userScores = await scoresQuery.ToListAsync();

            var result = submissions.Select(s =>
            {
                var scoresForSub = userScores.Where(sc => sc.SubmissionId == s.SubmissionId).ToList();
                var status = "pending";
                if (scoresForSub.Any())
                {
                    status = scoresForSub.All(sc => sc.IsLocked) ? "locked" : "scored";
                }

                return new
                {
                    s.SubmissionId,
                    s.RepositoryUrl,
                    s.DemoUrl,
                    s.SlideUrl,
                    s.SubmittedAt,
                    status,
                    team = new
                    {
                        s.Team!.TeamId,
                        s.Team.TeamName,
                        category = s.Team.Category!.CategoryName
                    },
                    round = new
                    {
                        s.Round!.RoundId,
                        s.Round.RoundName
                    }
                };
            }).ToList();

            return ServiceResult.Ok(result);
        }
    }
}
