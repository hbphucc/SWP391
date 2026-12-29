using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Score;
using SEAL.NET.Models.Entities;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class ScoreService : IScoreService
    {
        private readonly ApplicationDbContext _context;
        private readonly INotificationService _notificationService;
        private readonly IAuditLogService _auditLogService;
        private readonly ILogger<ScoreService> _logger;

        public ScoreService(
            ApplicationDbContext context,
            INotificationService notificationService,
            IAuditLogService auditLogService,
            ILogger<ScoreService> logger)
        {
            _context = context;
            _notificationService = notificationService;
            _auditLogService = auditLogService;
            _logger = logger;
        }

        private sealed record AuditEntry(string Action, string EntityType, string EntityId, string Description);

        public async Task<ServiceResult> SubmitScoreAsync(Guid judgeId, CreateScoreRequest request)
        {
            return await LockedTransaction.RunAsync(_context, _logger, EventLock.ToScore(request.SubmissionId), async () =>
            {
                var (outcome, audit) = await TrySubmitScoreAsync(judgeId, request);
                // In the same transaction, so a score never exists without its audit entry.
                if (outcome.Outcome == ServiceOutcome.Ok)
                    await _auditLogService.LogAsync(judgeId, audit!.Action, audit.EntityType, audit.EntityId, audit.Description);
                return outcome;
            });
        }

        private async Task<(ServiceResult Result, AuditEntry? Audit)> TrySubmitScoreAsync(
            Guid judgeId, CreateScoreRequest request)
        {
            var submission = await _context.Submissions
                .Include(s => s.Team)
                .Include(s => s.Round)
                    .ThenInclude(r => r!.Event)
                .FirstOrDefaultAsync(s => s.SubmissionId == request.SubmissionId);

            if (submission == null)
                return (ServiceResult.NotFound("Submission not found."), null);

            if (submission.Round!.IsCompleted)
                return (ServiceResult.BadRequest("This round is closed, so its scores can no longer change."), null);

            var notOngoing = EventRules.RefuseUnlessOngoing(submission.Round.Event.Status);
            if (notOngoing != null)
                return (notOngoing, null);

            var criteria = await _context.Criteria
                .FirstOrDefaultAsync(c =>
                    c.CriteriaId == request.CriteriaId &&
                    c.RoundId == submission.RoundId);

            if (criteria == null)
                return (ServiceResult.BadRequest("Criteria does not belong to this submission round."), null);

            if (request.ScoreValue < 0 || request.ScoreValue > criteria.MaxScore)
                return (ServiceResult.BadRequest($"Score must be between 0 and {criteria.MaxScore}."), null);

            var isAssigned = await _context.JudgeAssignments.AnyAsync(a =>
                a.JudgeId == judgeId &&
                a.RoundId == submission.RoundId &&
                a.CategoryId == submission.Team!.CategoryId &&
                (a.TeamId == null || a.TeamId == submission.TeamId));

            if (!isAssigned)
                return (ServiceResult.Forbidden(), null);

            // A category-wide assignment can legitimately cover a team this judge
            // mentors, so being assigned is not enough on its own.
            if (await ConflictOfInterest.MentorsTeamAsync(_context, judgeId, submission.TeamId))
                return (ServiceResult.BadRequest("You mentor this team, so you cannot also score it."), null);

            var existingScoresForJudge = await _context.Scores
                .Where(s =>
                    s.SubmissionId == request.SubmissionId &&
                    s.JudgeId == judgeId)
                .ToListAsync();

            if (existingScoresForJudge.Any(s => s.IsLocked))
                return (ServiceResult.BadRequest("Scores have already been finalized and cannot be edited."), null);

            var changed = RefuseIfChanged(submission, request.SubmissionRevision);
            if (changed != null)
                return (changed, null);

            var existingScore = existingScoresForJudge.FirstOrDefault(s =>
                s.CriteriaId == request.CriteriaId);

            if (existingScore != null)
            {
                existingScore.ScoreValue = request.ScoreValue;
                existingScore.Comment = request.Comment;
                existingScore.CreatedAt = DateTime.UtcNow;
                existingScore.SubmissionRevision = submission.Revision;

                await _context.SaveChangesAsync();
                return (ServiceResult.OkMessage("Score updated successfully."), new AuditEntry(
                    "update_score", "Score", existingScore.ScoreId.ToString(),
                    $"Updated score for team '{submission.Team?.TeamName}' in round '{submission.Round?.RoundName}'."));
            }

            var score = new Score
            {
                SubmissionId = request.SubmissionId,
                JudgeId = judgeId,
                CriteriaId = request.CriteriaId,
                SubmissionRevision = submission.Revision,
                ScoreValue = request.ScoreValue,
                Comment = request.Comment
            };

            _context.Scores.Add(score);
            await _context.SaveChangesAsync();
            return (ServiceResult.Ok(new { message = "Score submitted successfully.", score.ScoreId }), new AuditEntry(
                "submit_score", "Score", score.ScoreId.ToString(),
                $"Submitted score for team '{submission.Team?.TeamName}' in round '{submission.Round?.RoundName}'."));
        }

        /// <summary>
        /// The caller holds the submission's row, so it cannot change between this check and
        /// the commit. A draft is refused too, or it would mark a project the judge has not seen.
        /// </summary>
        private static ServiceResult? RefuseIfChanged(Submission submission, int seenRevision) =>
            submission.Revision == seenRevision
                ? null
                : ServiceResult.Conflict("SubmissionChanged", "This submission has changed. Reload it before scoring.");

        public async Task<ServiceResult> GetMyAssignedSubmissionsAsync(Guid judgeId)
        {
            var submissions = await _context.Submissions
                .Include(s => s.Team)
                    .ThenInclude(t => t.Category)
                .Include(s => s.Round)
                .Where(s => _context.JudgeAssignments.Any(a =>
                    a.JudgeId == judgeId &&
                    a.RoundId == s.RoundId &&
                    a.CategoryId == s.Team!.CategoryId &&
                    (a.TeamId == null || a.TeamId == s.TeamId)))
                .Select(s => new
                {
                    s.SubmissionId,
                    s.RepositoryUrl,
                    s.DemoUrl,
                    s.SlideUrl,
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
                })
                .ToListAsync();

            return ServiceResult.Ok(submissions);
        }

        public async Task<ServiceResult> GetEvaluationAsync(Guid judgeId, Guid submissionId, bool isAdmin)
        {
            var submission = await _context.Submissions
                .Include(s => s.Team)
                    .ThenInclude(t => t.Category)
                .Include(s => s.Round)
                .FirstOrDefaultAsync(s => s.SubmissionId == submissionId);

            if (submission == null)
                return ServiceResult.NotFound("Submission not found.");

            if (!isAdmin)
            {
                var isAssigned = await _context.JudgeAssignments.AnyAsync(a =>
                    a.JudgeId == judgeId &&
                    a.RoundId == submission.RoundId &&
                    a.CategoryId == submission.Team!.CategoryId &&
                    (a.TeamId == null || a.TeamId == submission.TeamId));

                if (!isAssigned)
                    return ServiceResult.Forbidden();

                if (await ConflictOfInterest.MentorsTeamAsync(_context, judgeId, submission.TeamId))
                    return ServiceResult.BadRequest("You mentor this team, so you cannot also score it.");
            }

            var criteria = await _context.Criteria
                .Where(c => c.RoundId == submission.RoundId)
                .ToListAsync();

            var scoresQuery = _context.Scores
                .Include(s => s.Judge)
                .Where(s => s.SubmissionId == submissionId);

            // A judge sees their own marks, drafts included. An admin sees the average that
            // the ranking uses, which leaves drafts out.
            scoresQuery = isAdmin
                ? scoresQuery.Where(s => s.IsLocked)
                : scoresQuery.Where(s => s.JudgeId == judgeId);

            var existingScores = await scoresQuery.ToListAsync();

            var isLocked = isAdmin || submission.Round!.IsCompleted || (existingScores.Any() && existingScores.All(s => s.IsLocked));

            var response = new ScoreEvaluationResponse
            {
                SubmissionId = submission.SubmissionId,
                RepositoryUrl = submission.RepositoryUrl,
                DemoUrl = submission.DemoUrl,
                SlideUrl = submission.SlideUrl,
                SubmittedAt = submission.SubmittedAt,
                SubmissionRevision = submission.Revision,
                HasOutdatedDraft = existingScores.Any(s => !s.IsLocked && s.SubmissionRevision != submission.Revision),
                IsLocked = isLocked,
                Team = new EvaluationTeamDto
                {
                    TeamId = submission.Team!.TeamId,
                    TeamName = submission.Team.TeamName,
                    Category = submission.Team.Category?.CategoryName ?? ""
                },
                Round = new EvaluationRoundDto
                {
                    RoundId = submission.Round!.RoundId,
                    RoundName = submission.Round.RoundName,
                    IsClosed = submission.Round.IsCompleted,
                    // Same rule RoundService.AdvanceRoundAsync applies when advancing
                    // or eliminating: the round's own threshold, or 40% of the total
                    // criteria weight when it has none.
                    PassThreshold = ScoreRules.PassThreshold(submission.Round, criteria.Sum(c => c.Weight))
                },
                Criteria = criteria.Select(c =>
                {
                    var scoresForCrit = existingScores.Where(s => s.CriteriaId == c.CriteriaId).ToList();
                    decimal? scoreValue = null;
                    string? comment = null;

                    if (isAdmin)
                    {
                        if (scoresForCrit.Any())
                        {
                            scoreValue = Math.Round(scoresForCrit.Average(s => s.ScoreValue), 2);
                            
                            var comments = scoresForCrit
                                .Where(s => !string.IsNullOrWhiteSpace(s.Comment))
                                .Select(s => $"{(s.Judge != null ? s.Judge.FullName : "Judge")}: {s.Comment}");

                            comment = comments.Any() ? string.Join("\n", comments) : null;
                        }
                    }
                    else
                    {
                        var existing = scoresForCrit.FirstOrDefault(s => s.JudgeId == judgeId);
                        if (existing != null && (existing.IsLocked || existing.SubmissionRevision == submission.Revision))
                            scoreValue = existing.ScoreValue;
                        comment = existing?.Comment;
                    }

                    return new CriterionScoreItemDto
                    {
                        CriteriaId = c.CriteriaId,
                        CriteriaName = c.CriteriaName,
                        Description = c.Description,
                        Weight = c.Weight,
                        MaxScore = c.MaxScore,
                        ScoreValue = scoreValue,
                        Comment = comment
                    };
                }).ToList()
            };

            return ServiceResult.Ok(response);
        }

        public async Task<ServiceResult> SaveEvaluationAsync(Guid judgeId, SaveEvaluationRequest request, bool isAdmin)
        {
            if (isAdmin)
                return ServiceResult.Forbidden();

            Submission? submission = null;
            var result = await LockedTransaction.RunAsync(_context, _logger, EventLock.ToScore(request.SubmissionId), async () =>
            {
                (var outcome, submission) = await TrySaveEvaluationAsync(judgeId, request);
                // In the same transaction, so a score never exists without its audit entry.
                if (outcome.Outcome == ServiceOutcome.Ok)
                    await AuditEvaluationAsync(judgeId, submission!, request.Finalize);
                return outcome;
            });

            if (result.Outcome == ServiceOutcome.Ok && request.Finalize)
                await AfterCommit.NotifyAsync(_context, _logger, () => NotifyTeamAsync(submission!));

            return result;
        }

        private async Task<(ServiceResult Result, Submission? Submission)> TrySaveEvaluationAsync(
            Guid judgeId, SaveEvaluationRequest request)
        {
            var submission = await _context.Submissions
                .Include(s => s.Team)
                    .ThenInclude(t => t!.Members)
                .Include(s => s.Round)
                    .ThenInclude(r => r!.Event)
                .FirstOrDefaultAsync(s => s.SubmissionId == request.SubmissionId);

            if (submission == null)
                return (ServiceResult.NotFound("Submission not found."), null);

            if (submission.Round!.IsCompleted)
                return (ServiceResult.BadRequest("This round is closed, so its scores can no longer change."), null);

            var notOngoing = EventRules.RefuseUnlessOngoing(submission.Round.Event.Status);
            if (notOngoing != null)
                return (notOngoing, null);

            var isAssigned = await _context.JudgeAssignments.AnyAsync(a =>
                a.JudgeId == judgeId &&
                a.RoundId == submission.RoundId &&
                a.CategoryId == submission.Team!.CategoryId &&
                (a.TeamId == null || a.TeamId == submission.TeamId));

            if (!isAssigned)
                return (ServiceResult.Forbidden(), null);

            if (await ConflictOfInterest.MentorsTeamAsync(_context, judgeId, submission.TeamId))
                return (ServiceResult.BadRequest("You mentor this team, so you cannot also score it."), null);

            // Check if already locked
            var existingScores = await _context.Scores
                .Where(s => s.SubmissionId == request.SubmissionId && s.JudgeId == judgeId)
                .ToListAsync();

            if (existingScores.Any(s => s.IsLocked))
                return (ServiceResult.BadRequest("Scores have already been finalized and cannot be edited."), null);

            var changed = RefuseIfChanged(submission, request.SubmissionRevision);
            if (changed != null)
                return (changed, null);

            // Load criteria for this round to validate score ranges
            var roundCriteria = await _context.Criteria
                .Where(c => c.RoundId == submission.RoundId)
                .ToListAsync();

            var roundCriteriaIds = roundCriteria.Select(c => c.CriteriaId).ToHashSet();

            var distinctScores = request.Scores.GroupBy(s => s.CriteriaId).Select(g => g.Last()).ToList();

            foreach (var item in distinctScores)
            {
                if (!roundCriteriaIds.Contains(item.CriteriaId))
                    return (ServiceResult.BadRequest($"Criteria {item.CriteriaId} does not belong to this submission's round."), null);

                var criteriaEntity = roundCriteria.First(c => c.CriteriaId == item.CriteriaId);
                if (item.ScoreValue < 0 || item.ScoreValue > criteriaEntity.MaxScore)
                    return (ServiceResult.BadRequest($"Score for '{criteriaEntity.CriteriaName}' must be between 0 and {criteriaEntity.MaxScore}."), null);
            }

            if (request.Finalize)
            {
                // The team may still change its links, and the score would then be for something else.
                if (DateTime.UtcNow <= submission.Round.SubmissionDeadline)
                    return (ServiceResult.Conflict(
                        "SubmissionsOpen",
                        "Teams can still change their project until the submission deadline. Save a draft for now and finalize it afterwards."), null);

                // Locking now would leave the judge unable to score criteria added later.
                if (!ScoreRules.CanGivePoints(roundCriteria))
                    return (ServiceResult.BadRequest("This round has no criteria that give points yet, so scores cannot be finalized."), null);

                // A missing mark would silently count as zero once locked. A draft mark for an
                // earlier revision is as good as missing.
                var scored = distinctScores.Select(s => s.CriteriaId)
                    .Concat(existingScores
                        .Where(s => s.SubmissionRevision == submission.Revision)
                        .Select(s => s.CriteriaId))
                    .ToHashSet();
                var missing = roundCriteria.Where(c => !scored.Contains(c.CriteriaId)).Select(c => c.CriteriaName).ToList();
                if (missing.Count > 0)
                    return (ServiceResult.BadRequest($"Score every criterion before finalizing. Missing: {string.Join(", ", missing)}."), null);

                // Marks saved by an earlier draft lock too, even when not sent again.
                foreach (var existing in existingScores)
                    existing.IsLocked = true;
            }

            // Upsert scores
            foreach (var item in distinctScores)
            {
                var existing = existingScores.FirstOrDefault(s => s.CriteriaId == item.CriteriaId);
                if (existing != null)
                {
                    existing.ScoreValue = item.ScoreValue;
                    existing.Comment = item.Comment;
                    existing.CreatedAt = DateTime.UtcNow;
                    existing.SubmissionRevision = submission.Revision;
                }
                else
                {
                    _context.Scores.Add(new Score
                    {
                        SubmissionId = request.SubmissionId,
                        JudgeId = judgeId,
                        CriteriaId = item.CriteriaId,
                        SubmissionRevision = submission.Revision,
                        ScoreValue = item.ScoreValue,
                        Comment = item.Comment,
                        IsLocked = request.Finalize
                    });
                }
            }

            await _context.SaveChangesAsync();
            return (ServiceResult.OkMessage(request.Finalize
                ? "Scores finalized and locked successfully."
                : "Draft scores saved successfully."), submission);
        }

        private Task AuditEvaluationAsync(Guid judgeId, Submission submission, bool finalized)
        {
            var subject = $"evaluation for team '{submission.Team?.TeamName}' in round '{submission.Round?.RoundName}'.";
            return _auditLogService.LogAsync(
                judgeId,
                finalized ? "finalize_score" : "save_score_draft",
                "ScoreEvaluation",
                submission.SubmissionId.ToString(),
                finalized ? $"Finalized {subject}" : $"Saved draft {subject}");
        }

        private Task NotifyTeamAsync(Submission submission) =>
            _notificationService.CreateForUsersAsync(
                submission.Team!.Members.Select(m => m.UserId),
                "Your submission has been scored",
                $"A judge has finalized the evaluation of your submission for round '{submission.Round!.RoundName}'. " +
                "Open the Submission page to view your score and the judge's feedback.",
                "success");
    }
}
