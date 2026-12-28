using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Round;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class RoundService : IRoundService
    {
        private readonly ApplicationDbContext _context;
        private readonly INotificationService _notificationService;
        private readonly ILogger<RoundService> _logger;

        public RoundService(
            ApplicationDbContext context, INotificationService notificationService, ILogger<RoundService> logger)
        {
            _context = context;
            _notificationService = notificationService;
            _logger = logger;
        }

        public async Task<ServiceResult> GetRoundsAsync(Guid eventId)
        {
            var eventExists = await _context.Events.AnyAsync(e => e.EventId == eventId);
            if (!eventExists)
                return ServiceResult.NotFound("Event not found.");

            var rounds = await _context.Rounds
                .Where(r => r.EventId == eventId)
                .Include(r => r.PromptDocument)
                .OrderBy(r => r.RoundOrder)
                .Select(r => new
                {
                    r.RoundId,
                    r.RoundName,
                    r.SubmissionDeadline,
                    r.RoundOrder,
                    r.MaxTeamsAdvancing,
                    HasSubmissions = r.Submissions.Any(),
                    r.EventId,
                    r.PassThreshold,
                    r.IsCompleted,
                    r.IsCalibration,
                    r.PromptDocumentId,
                    PromptFileName = r.PromptDocument != null ? r.PromptDocument.FileName : null,
                    criteria = r.CriteriaList.Select(c => new
                    {
                        c.CriteriaId,
                        c.CriteriaName,
                        c.Description,
                        c.Weight,
                        c.MaxScore,
                        criterionType = c.CriterionType.ToString()
                    }).ToList()
                })
                .ToListAsync();

            return ServiceResult.Ok(rounds);
        }

        public async Task<ServiceResult> GetRoundByIdAsync(Guid eventId, Guid roundId)
        {
            var round = await _context.Rounds
                .Where(r => r.EventId == eventId && r.RoundId == roundId)
                .Include(r => r.PromptDocument)
                .Select(r => new
                {
                    r.RoundId,
                    r.RoundName,
                    r.SubmissionDeadline,
                    r.RoundOrder,
                    r.MaxTeamsAdvancing,
                    HasSubmissions = r.Submissions.Any(),
                    r.EventId,
                    r.PassThreshold,
                    r.IsCompleted,
                    r.IsCalibration,
                    r.PromptDocumentId,
                    PromptFileName = r.PromptDocument != null ? r.PromptDocument.FileName : null
                })
                .FirstOrDefaultAsync();

            if (round == null)
                return ServiceResult.NotFound("Round not found.");

            return ServiceResult.Ok(round);
        }

        public async Task<ServiceResult> CreateRoundAsync(Guid eventId, CreateRoundRequest request)
        {
            var eventItem = await _context.Events.FindAsync(eventId);

            if (eventItem == null)
                return ServiceResult.NotFound("Event not found.");

            if (request.SubmissionDeadline < eventItem.StartDate || request.SubmissionDeadline > eventItem.EndDate)
                return ServiceResult.BadRequest("SubmissionDeadline must be within event date range.");

            var duplicateOrder = await _context.Rounds.AnyAsync(r =>
                r.EventId == eventId &&
                r.RoundOrder == request.RoundOrder);

            if (duplicateOrder)
                return ServiceResult.BadRequest("RoundOrder already exists in this event.");

            var round = new Round
            {
                EventId = eventId,
                RoundName = request.RoundName,
                SubmissionDeadline = request.SubmissionDeadline,
                RoundOrder = request.RoundOrder,
                MaxTeamsAdvancing = request.MaxTeamsAdvancing,
                PassThreshold = request.PassThreshold,
                IsCalibration = request.IsCalibration,
                PromptDocumentId = request.PromptDocumentId
            };

            _context.Rounds.Add(round);
            await _context.SaveChangesAsync();

            // A team takes its starting round when it registers, so a team that
            // signed up before this event had any rounds got none, and nothing ever
            // went back for it. Such a team can never be given a mentor or make a
            // submission — both match on CurrentRoundId — with nothing on screen
            // saying why. Placing them in the event's lowest-order round heals that
            // the same way whichever round is being added, and never pushes a team
            // past a round it has not competed in.
            var openingRound = await _context.Rounds
                .Where(r => r.EventId == eventId && !(r.IsCalibration && r.IsCompleted))
                .OrderBy(r => r.RoundOrder)
                .Select(r => new { r.RoundId, r.RoundName })
                .FirstAsync();

            var adopted = await _context.Teams
                .Where(t => t.CurrentRoundId == null && t.Category.EventId == eventId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.CurrentRoundId, openingRound.RoundId));

            return ServiceResult.Created(
                "GetRoundById",
                new { eventId, roundId = round.RoundId },
                new
                {
                    // Names the round they landed in, which is not necessarily the
                    // one just created.
                    message = adopted == 0
                        ? "Round created successfully."
                        : $"Round created successfully. {adopted} team(s) registered earlier were placed in {openingRound.RoundName}.",
                    round.RoundId
                });
        }

        public async Task<ServiceResult> UpdateRoundAsync(Guid eventId, Guid roundId, UpdateRoundRequest request)
        {
            var round = await _context.Rounds
                .FirstOrDefaultAsync(r => r.EventId == eventId && r.RoundId == roundId);

            if (round == null)
                return ServiceResult.NotFound("Round not found.");

            var eventItem = await _context.Events.FindAsync(eventId);

            if (eventItem == null)
                return ServiceResult.NotFound("Event not found.");

            if (request.SubmissionDeadline < eventItem.StartDate || request.SubmissionDeadline > eventItem.EndDate)
                return ServiceResult.BadRequest("SubmissionDeadline must be within event date range.");

            var hasSubmissions = await _context.Submissions.AnyAsync(s => s.RoundId == roundId);
            if (hasSubmissions &&
                (request.RoundName != round.RoundName
                    || request.RoundOrder != round.RoundOrder
                    || request.MaxTeamsAdvancing != round.MaxTeamsAdvancing))
            {
                return ServiceResult.BadRequest(
                    "After a submission has been made, only the submission deadline can be changed.");
            }

            var duplicateOrder = await _context.Rounds.AnyAsync(r =>
                r.EventId == eventId &&
                r.RoundId != roundId &&
                r.RoundOrder == request.RoundOrder);

            if (duplicateOrder)
                return ServiceResult.BadRequest("RoundOrder already exists in this event.");

            round.RoundName = request.RoundName;
            round.SubmissionDeadline = request.SubmissionDeadline;
            round.RoundOrder = request.RoundOrder;
            round.MaxTeamsAdvancing = request.MaxTeamsAdvancing;
            round.PassThreshold = request.PassThreshold;
            round.IsCalibration = request.IsCalibration;
            round.PromptDocumentId = request.PromptDocumentId;

            await _context.SaveChangesAsync();

            return ServiceResult.OkMessage("Round updated successfully.");
        }

        public async Task<ServiceResult> DeleteRoundAsync(Guid eventId, Guid roundId)
        {
            var round = await _context.Rounds
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.EventId == eventId && r.RoundId == roundId);

            if (round == null)
                return ServiceResult.NotFound("Round not found.");

            // Retrying connections mean EF refuses a transaction opened by hand: a
            // retry has to replay the whole unit, not resume half of one. Every step
            // below is a filtered delete, so replaying after a rollback is safe.
            var strategy = _context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
            await using var transaction = await _context.Database.BeginTransactionAsync();

            await _context.Scores
                .Where(s => s.Submission!.RoundId == roundId || s.Criteria!.RoundId == roundId)
                .ExecuteDeleteAsync();
            await _context.JudgeAssignments
                .Where(j => j.RoundId == roundId)
                .ExecuteDeleteAsync();
            await _context.Submissions
                .Where(s => s.RoundId == roundId)
                .ExecuteDeleteAsync();
            await _context.Criteria
                .Where(c => c.RoundId == roundId)
                .ExecuteDeleteAsync();
            await _context.Teams
                .Where(t => t.CurrentRoundId == roundId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.CurrentRoundId, (Guid?)null));
            await _context.Rounds
                .Where(r => r.RoundId == roundId)
                .ExecuteDeleteAsync();

            await transaction.CommitAsync();
            });

            return ServiceResult.OkMessage("Round deleted successfully.");
        }

        private sealed record Notice(List<Guid> UserIds, string Title, string Message, string Type);

        public async Task<ServiceResult> AdvanceRoundAsync(Guid roundId)
        {
            var notices = new List<Notice>();
            // Waits for scores and submissions being saved, and holds back new ones until the round is closed.
            FormattableString lockRound = $"""SELECT 1 FROM "Rounds" WHERE "RoundId" = {roundId} FOR UPDATE""";
            var result = await LockedTransaction.RunAsync(_context, _logger, lockRound, () =>
            {
                notices.Clear();
                return TryAdvanceRoundAsync(roundId, notices);
            });

            if (result.Outcome != ServiceOutcome.Ok)
                return result;

            // One at a time, so a notice that fails does not stop the others.
            foreach (var notice in notices)
                await AfterCommit.NotifyAsync(_context, _logger, () => _notificationService.CreateForUsersAsync(
                    notice.UserIds, notice.Title, notice.Message, notice.Type));

            return result;
        }

        /// <summary>
        /// Results need scores. Without criteria that give points every team would pass with
        /// zero, and a project nobody has finished judging would count as zero.
        /// </summary>
        private static ServiceResult? RefuseIfNotReady(
            Round round, IEnumerable<Criteria> criteria, IEnumerable<Team> teams)
        {
            if (!ScoreRules.CanGivePoints(criteria))
                return ServiceResult.Conflict(
                    "InvalidScoringConfiguration",
                    $"{round.RoundName} has no criteria that give points. Add criteria from the templates before closing it.");

            var waiting = teams
                .Where(t => t.Submissions.Any(s => s.RoundId == round.RoundId && !s.Scores.Any(score => score.IsLocked)))
                .Select(t => t.TeamName)
                .Order()
                .ToList();

            return waiting.Count == 0
                ? null
                : ServiceResult.Conflict(
                    "ScoringIncomplete",
                    $"No judge has finalized a score yet for: {string.Join(", ", waiting)}.");
        }

        /// <summary>Applies the results and stages the notices. The caller commits and sends them.</summary>
        private async Task<ServiceResult> TryAdvanceRoundAsync(Guid roundId, List<Notice> notices)
        {
            var currentRound = await _context.Rounds
                .FirstOrDefaultAsync(r => r.RoundId == roundId);

            if (currentRound == null)
                return ServiceResult.NotFound("Round not found.");

            // Idempotency guard: once the event is Completed, advancing again would
            // recompute ranks and re-fire notifications. Reject early.
            var hostEvent = await _context.Events.FindAsync(currentRound.EventId);
            if (hostEvent != null && hostEvent.Status == EventStatus.Completed)
                return ServiceResult.BadRequest("This event has already been completed.");

            // Its results are out. Closing it again would judge a team that was not part of them.
            if (currentRound.IsCompleted)
                return ServiceResult.BadRequest("This round has already been closed.");

            var nextRound = await _context.Rounds
                .Where(r => r.EventId == currentRound.EventId &&
                            r.RoundOrder > currentRound.RoundOrder &&
                            // Never advance teams into a practice round.
                            !r.IsCalibration)
                .OrderBy(r => r.RoundOrder)
                .FirstOrDefaultAsync();

            if (currentRound.IsCalibration)
                return await ClosePracticeRoundAsync(currentRound, nextRound, notices);

            if (nextRound == null)
            {
                var allRounds = await _context.Rounds
                    // Calibration rounds are practice; averaging them in would drag
                    // every team's final score toward their warm-up performance.
                    .Where(r => r.EventId == currentRound.EventId && !r.IsCalibration)
                    .ToListAsync();

                var finalTeams = await _context.Teams
                    .Include(t => t.Category)
                    .Include(t => t.Members)
                    .Include(t => t.Submissions)
                        .ThenInclude(s => s.Scores)
                            .ThenInclude(sc => sc.Criteria)
                    .Where(t =>
                        t.CurrentRoundId == roundId &&
                        t.Status == TeamStatus.Approved)
                    .ToListAsync();

                if (!finalTeams.Any())
                    return ServiceResult.BadRequest("No active teams found for the final round (they may have already been processed).");

                var eventPrizes = await _context.Prizes
                    .Where(p => p.EventId == currentRound.EventId)
                    .OrderBy(p => p.Rank)
                    .ToListAsync();

                // Same pass rule the intermediate rounds use. Without it the final
                // round only ranked teams and left every one of them Approved, so a
                // team that finished below the bar was never marked Eliminated.
                var finalCriteria = await _context.Criteria.Where(c => c.RoundId == roundId).ToListAsync();
                var finalThreshold = ScoreRules.PassThreshold(currentRound, finalCriteria.Sum(c => c.Weight));

                var finalRefusal = RefuseIfNotReady(currentRound, finalCriteria, finalTeams);
                if (finalRefusal != null)
                    return finalRefusal;

                var groupedByFinalCategory = finalTeams.GroupBy(t => t.CategoryId);
                var finalResults = new List<object>();

                foreach (var categoryGroup in groupedByFinalCategory)
                {
                    var rankedTeams = categoryGroup
                        .Select(t => new
                        {
                            Team = t,
                            TotalScore = ScoreRules.AverageAcrossRounds(t, allRounds),
                            CategoryName = t.Category?.CategoryName ?? string.Empty,
                            SubmittedAt = t.Submissions.FirstOrDefault(s => s.RoundId == roundId)?.SubmittedAt
                        })
                        .InRankOrder(x => x.TotalScore, x => x.SubmittedAt, x => x.Team.TeamId)
                        // The ranking lists only teams that submitted to the final, so a
                        // team that did not must not take a place above them. The sort is
                        // stable, so the order above holds within each group.
                        .OrderBy(x => x.SubmittedAt == null)
                        .ToList();

                    for (int i = 0; i < rankedTeams.Count; i++)
                    {
                        var item = rankedTeams[i];
                        int rank = i + 1;
                        item.Team.FinalRank = rank;

                        // Ranking alone is not a pass. A team below the threshold is
                        // eliminated and takes neither the prize nor the Champion title,
                        // even when it happens to top a category where everyone failed.
                        // Neither does a team that skipped the final, whatever its earlier scores.
                        var passedFinal = item.SubmittedAt != null && item.TotalScore >= finalThreshold;

                        var matchedPrize = !passedFinal ? null : eventPrizes.FirstOrDefault(p =>
                            p.Rank == rank &&
                            !string.IsNullOrEmpty(p.Track) &&
                            p.Track.Equals(item.CategoryName, StringComparison.OrdinalIgnoreCase));

                        if (passedFinal && matchedPrize == null)
                        {
                            matchedPrize = eventPrizes.FirstOrDefault(p =>
                                p.Rank == rank &&
                                string.IsNullOrEmpty(p.Track));
                        }

                        if (matchedPrize != null)
                        {
                            item.Team.FinalPrize = $"{matchedPrize.Title} ({matchedPrize.Amount})";
                        }

                        if (!passedFinal)
                        {
                            item.Team.Status = TeamStatus.Eliminated;
                            // Mirrors the intermediate-round wording, and asks the same
                            // question it does: was anything submitted for THIS round.
                            item.Team.EliminationReason = item.SubmittedAt != null
                                ? $"Eliminated because score was below the pass threshold ({finalThreshold:F1})."
                                : "Eliminated because no project was submitted.";
                            item.Team.EliminatedAt = DateTime.UtcNow;
                        }
                        else if (rank == 1)
                        {
                            item.Team.Status = TeamStatus.Champion;
                        }

                        finalResults.Add(new
                        {
                            item.Team.TeamId,
                            item.Team.TeamName,
                            categoryName = item.CategoryName,
                            finalRank = rank,
                            finalPrize = item.Team.FinalPrize,
                            totalScore = item.TotalScore
                        });

                        var memberIds = item.Team.Members.Select(m => m.UserId).ToList();
                        if (memberIds.Any())
                        {
                          var notificationMessage = item.SubmittedAt == null
                            ? $"Your team {item.Team.TeamName} did not submit a project for the final round of the {item.CategoryName} track."
                            : !passedFinal
                            ? $"Your team {item.Team.TeamName} did not pass the final round of the {item.CategoryName} track. A score of {finalThreshold:F1} was required."
                            : matchedPrize != null
                            ? $"Congratulations! Your team {item.Team.TeamName} finished in the Top {rank} of the {item.CategoryName} track. You have won the prize: {matchedPrize.Title} worth {matchedPrize.Amount}."
                            : $"Your team {item.Team.TeamName} has completed the competition in the Top {rank} of the {item.CategoryName} track.";
                            
                            notices.Add(new Notice(
                                memberIds,
                                "Final Competition Results",
                                notificationMessage,
                                "competition_results"));
                        }
                    }
                }

                var eventItem = await _context.Events.FindAsync(currentRound.EventId);
                if (eventItem != null)
                {
                    eventItem.Status = EventStatus.Completed;
                }
                currentRound.IsCompleted = true;

                await _context.SaveChangesAsync();

                return ServiceResult.Ok(new
                {
                    message = "Competition completed successfully. All teams have been ranked, prizes awarded, and notifications sent.",
                    eventCompleted = true,
                    finalResults
                });
            }

            var teams = await _context.Teams
                .Include(t => t.Category)
                .Include(t => t.Members)
                .Include(t => t.Submissions.Where(s => s.RoundId == roundId))
                    .ThenInclude(s => s.Scores)
                        .ThenInclude(sc => sc.Criteria)
                .Where(t =>
                    t.CurrentRoundId == roundId &&
                    t.Status == TeamStatus.Approved)
                .ToListAsync();

            if (!teams.Any())
                return ServiceResult.BadRequest("No active teams found for this round (they may have already been advanced or eliminated).");

            // Threshold to be considered "passing". When the round has an explicit
            // PassThreshold we use it; otherwise we derive it from the criteria
            // weights (40% of the weight total). For rounds whose weights sum to 100
            // the derived value is 40, preserving the legacy hard-coded behavior.
            var criteria = await _context.Criteria.Where(c => c.RoundId == roundId).ToListAsync();
            var effectiveThreshold = ScoreRules.PassThreshold(currentRound, criteria.Sum(c => c.Weight));

            var refusal = RefuseIfNotReady(currentRound, criteria, teams);
            if (refusal != null)
                return refusal;

            var groupedByCategory = teams
                .GroupBy(t => t.CategoryId);

            var advancedTeams = new List<object>();
            var eliminatedTeams = new List<object>();

            foreach (var categoryGroup in groupedByCategory)
            {
                var rankedTeams = categoryGroup
                    .Select(t => new
                    {
                        Team = t,
                        TotalScore = ScoreRules.SubmissionScore(t.Submissions.FirstOrDefault()),
                        t.Submissions.FirstOrDefault()?.SubmittedAt,
                        Submitted = t.Submissions.Count > 0
                    })
                    .InRankOrder(x => x.TotalScore, x => x.SubmittedAt, x => x.Team.TeamId)
                    .ToList();

                var submittedTeams = rankedTeams.Where(x => x.Submitted).ToList();
                var unsubmittedTeams = rankedTeams.Where(x => !x.Submitted).ToList();

                var passingTeams = submittedTeams.Where(x => x.TotalScore >= effectiveThreshold).ToList();
                var failingTeams = submittedTeams.Where(x => x.TotalScore < effectiveThreshold).ToList();

                var winners = currentRound.MaxTeamsAdvancing > 0
                    ? passingTeams.Take(currentRound.MaxTeamsAdvancing).ToList()
                    : passingTeams;

                var losers = currentRound.MaxTeamsAdvancing > 0
                    ? passingTeams.Skip(currentRound.MaxTeamsAdvancing).Concat(failingTeams).Concat(unsubmittedTeams).ToList()
                    : failingTeams.Concat(unsubmittedTeams).ToList();

                foreach (var item in winners)
                {
                    item.Team.CurrentRoundId = nextRound.RoundId;
                    item.Team.Status = TeamStatus.Approved;

                    advancedTeams.Add(new
                    {
                        item.Team.TeamId,
                        item.Team.TeamName,
                        categoryId = item.Team.CategoryId,
                        totalScore = item.TotalScore
                    });

                    var memberIds = item.Team.Members.Select(m => m.UserId).ToList();
                    if (memberIds.Any())
                    {
                        notices.Add(new Notice(
                            memberIds,
                            "Advanced to next round",
                            $"Congratulations! Team {item.Team.TeamName} has advanced to {nextRound.RoundName} with a total score of {item.TotalScore:F1}.",
                            "round_advance"));
                    }
                }

                foreach (var item in losers)
                {
                    item.Team.Status = TeamStatus.Eliminated;
                    if (!item.Submitted)
                    {
                        item.Team.EliminationReason = "Eliminated because no project was submitted.";
                    }
                    else if (item.TotalScore < effectiveThreshold)
                    {
                        item.Team.EliminationReason = $"Eliminated because score was below the pass threshold ({effectiveThreshold:F1}).";
                    }
                    else
                    {
                        item.Team.EliminationReason = $"Eliminated because team did not place in the top {currentRound.MaxTeamsAdvancing} of track.";
                    }
                    item.Team.EliminatedAt = DateTime.UtcNow;

                    eliminatedTeams.Add(new
                    {
                        item.Team.TeamId,
                        item.Team.TeamName,
                        categoryId = item.Team.CategoryId,
                        totalScore = item.TotalScore
                    });

                    var memberIds = item.Team.Members.Select(m => m.UserId).ToList();
                    if (memberIds.Any())
                    {
                        var reasonMsg = !item.Submitted
                            ? "no project was submitted before the deadline"
                            : (item.TotalScore < effectiveThreshold
                                ? $"score was {item.TotalScore:F1} (minimum required: {effectiveThreshold:F1})"
                                : $"team did not place in the top {currentRound.MaxTeamsAdvancing} based on scores (your score: {item.TotalScore:F1})");

                        notices.Add(new Notice(
                            memberIds,
                            "Team eliminated",
                            $"Team {item.Team.TeamName} was eliminated after {currentRound.RoundName} because {reasonMsg}.",
                            "round_eliminate"));
                    }
                }
            }

            currentRound.IsCompleted = true;
            await _context.SaveChangesAsync();

            var teamsNeedingJudges = await CountTeamsWithoutJudgeAsync(nextRound);

            var successMessage = currentRound.MaxTeamsAdvancing > 0
                ? $"Round advanced successfully. Selected the top {currentRound.MaxTeamsAdvancing} teams based on scores."
                : $"Round advanced successfully based on pass threshold (>= {effectiveThreshold:F1}).";

            return ServiceResult.Ok(new
            {
                message = successMessage,
                fromRound = new
                {
                    currentRound.RoundId,
                    currentRound.RoundName
                },
                toRound = new
                {
                    nextRound.RoundId,
                    nextRound.RoundName
                },
                teamsNeedingJudges,
                advancedTeams,
                eliminatedTeams
            });
        }

        /// <summary>
        /// A practice round decides nothing: every team moves on, with or without a
        /// submission or a score, and nobody is eliminated.
        /// </summary>
        private async Task<ServiceResult> ClosePracticeRoundAsync(Round practice, Round? nextRound, List<Notice> notices)
        {
            // Teams still waiting for approval move too, or they would be left in a closed round.
            var teams = await _context.Teams
                .Include(t => t.Members)
                .Where(t => t.CurrentRoundId == practice.RoundId &&
                            (t.Status == TeamStatus.Approved || t.Status == TeamStatus.Pending))
                .ToListAsync();

            if (teams.Count > 0 && nextRound == null)
                return ServiceResult.Conflict(
                    "NoScoredRound",
                    $"{practice.RoundName} is a practice round and no scored round follows it. Add one before closing it.");

            foreach (var team in teams)
            {
                team.CurrentRoundId = nextRound!.RoundId;
                if (team.Status == TeamStatus.Approved)
                    notices.Add(new Notice(
                        team.Members.Select(m => m.UserId).ToList(),
                        "Practice round finished",
                        $"{practice.RoundName} has ended. Team {team.TeamName} continues to {nextRound.RoundName}.",
                        "round_advance"));
            }

            practice.IsCompleted = true;
            await _context.SaveChangesAsync();

            return ServiceResult.Ok(new
            {
                message = "Practice round closed. No team was eliminated.",
                fromRound = new { practice.RoundId, practice.RoundName },
                toRound = nextRound == null ? null : new { nextRound.RoundId, nextRound.RoundName },
                teamsNeedingJudges = nextRound == null ? 0 : await CountTeamsWithoutJudgeAsync(nextRound),
                advancedTeams = teams.Select(t => new { t.TeamId, t.TeamName, categoryId = t.CategoryId }),
                eliminatedTeams = Array.Empty<object>()
            });
        }

        private async Task<int> CountTeamsWithoutJudgeAsync(Round nextRound)
        {
            // After advance, how many teams in the new round have no judge yet?
            // A judge can be assigned per-team (TeamId != null) or category-wide
            // (TeamId == null) — both cover a team. We surface this count so the
            // admin UI can prompt "N teams have no judge for {nextRound} yet."
            var teamsInNextRound = await _context.Teams
                .Where(t => t.CurrentRoundId == nextRound.RoundId && t.Status == TeamStatus.Approved)
                .Select(t => new { t.TeamId, t.CategoryId })
                .ToListAsync();

            var categoryWideJudgedCategories = await _context.JudgeAssignments
                .Where(ja => ja.RoundId == nextRound.RoundId && ja.TeamId == null)
                .Select(ja => ja.CategoryId)
                .Distinct()
                .ToListAsync();

            var perTeamJudgedTeamIds = await _context.JudgeAssignments
                .Where(ja => ja.RoundId == nextRound.RoundId && ja.TeamId != null)
                .Select(ja => ja.TeamId!.Value)
                .Distinct()
                .ToListAsync();

            return teamsInNextRound
                .Count(t => !categoryWideJudgedCategories.Contains(t.CategoryId) &&
                            !perTeamJudgedTeamIds.Contains(t.TeamId));
        }
    }
}
