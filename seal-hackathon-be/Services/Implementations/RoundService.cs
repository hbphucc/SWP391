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
        private readonly IAuditLogService _auditLogService;
        private readonly ILogger<RoundService> _logger;

        public RoundService(
            ApplicationDbContext context,
            INotificationService notificationService,
            IAuditLogService auditLogService,
            ILogger<RoundService> logger)
        {
            _context = context;
            _notificationService = notificationService;
            _auditLogService = auditLogService;
            _logger = logger;
        }

        public async Task<ServiceResult> GetRoundsAsync(Guid eventId, bool includeNonPublic)
        {
            var eventExists = await _context.Events.VisibleTo(includeNonPublic).AnyAsync(e => e.EventId == eventId);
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
                    PromptDocumentId = includeNonPublic ? r.PromptDocumentId : null,
                    PromptFileName = includeNonPublic && r.PromptDocument != null ? r.PromptDocument.FileName : null,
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

        public async Task<ServiceResult> GetRoundByIdAsync(Guid eventId, Guid roundId, bool includeNonPublic)
        {
            var round = await _context.Events.VisibleTo(includeNonPublic)
                .SelectMany(e => e.Rounds)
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
                    PromptDocumentId = includeNonPublic ? r.PromptDocumentId : null,
                    PromptFileName = includeNonPublic && r.PromptDocument != null ? r.PromptDocument.FileName : null
                })
                .FirstOrDefaultAsync();

            if (round == null)
                return ServiceResult.NotFound("Round not found.");

            return ServiceResult.Ok(round);
        }

        /// <summary>
        /// A team starts here when it registers. A practice round that has ended is skipped:
        /// its teams have moved on.
        /// </summary>
        private IQueryable<Round> OpeningRound(Guid eventId) => _context.Rounds
            .Where(r => r.EventId == eventId && !(r.IsCalibration && r.IsCompleted))
            .OrderBy(r => r.RoundOrder);

        /// <summary>
        /// Teams only move forward, so nobody would ever reach an open round placed before
        /// one that has closed.
        /// </summary>
        private async Task<ServiceResult?> RefuseOrderAsync(Guid eventId, int roundOrder, Guid? roundId = null)
        {
            var others = await _context.Rounds
                .Where(r => r.EventId == eventId && r.RoundId != roundId && r.RoundOrder >= roundOrder)
                .Select(r => new { r.RoundName, r.RoundOrder, r.IsCompleted })
                .ToListAsync();

            if (others.Any(r => r.RoundOrder == roundOrder))
                return ServiceResult.BadRequest("RoundOrder already exists in this event.");

            var closed = others.Find(r => r.IsCompleted);
            return closed == null
                ? null
                : ServiceResult.Conflict(
                    "RoundClosed", $"{closed.RoundName} has already closed, so this round has to come after it.");
        }

        private static readonly TeamStatus[] CanStillCompete =
            [TeamStatus.Pending, .. EventRules.Competing];

        /// <summary>
        /// A team that has reached a round never goes back, so an open scored round placed
        /// before it would be skipped and count as zero in the final score. Takes the round
        /// as it is about to be.
        /// </summary>
        private async Task<ServiceResult?> RefuseIfTeamsWouldSkipAsync(
            Guid eventId, Guid? roundId, int roundOrder, bool isCalibration)
        {
            var others = _context.Rounds.Where(r => r.EventId == eventId && r.RoundId != roundId);

            var skipsThisOne = !isCalibration && await others.AnyAsync(r =>
                r.RoundOrder > roundOrder &&
                _context.Teams.Any(t => t.CurrentRoundId == r.RoundId && CanStillCompete.Contains(t.Status)));

            var skipsAnother = !skipsThisOne && roundId != null &&
                await _context.Teams.AnyAsync(t => t.CurrentRoundId == roundId && CanStillCompete.Contains(t.Status)) &&
                await others.AnyAsync(r => r.RoundOrder < roundOrder && !r.IsCalibration && !r.IsCompleted);

            return skipsThisOne || skipsAnother
                ? ServiceResult.Conflict(
                    "TeamsWouldSkipRound",
                    "Teams have already been placed in a round, and with this order they would skip a scored round before it.")
                : null;
        }

        public Task<ServiceResult> CreateRoundAsync(Guid eventId, CreateRoundRequest request) =>
            LockedTransaction.RunAsync(
                _context, _logger, EventLock.ToChangeEvent(eventId), () => TryCreateRoundAsync(eventId, request));

        private async Task<ServiceResult> TryCreateRoundAsync(Guid eventId, CreateRoundRequest request)
        {
            var eventItem = await _context.Events.FindAsync(eventId);

            if (eventItem == null)
                return ServiceResult.NotFound("Event not found.");

            var refusal = EventRules.RefuseIfOver(eventItem.Status)
                ?? await RefuseOrderAsync(eventId, request.RoundOrder)
                ?? await RefuseIfTeamsWouldSkipAsync(eventId, null, request.RoundOrder, request.IsCalibration);
            if (refusal != null)
                return refusal;

            if (request.SubmissionDeadline < eventItem.StartDate || request.SubmissionDeadline > eventItem.EndDate)
                return ServiceResult.BadRequest("SubmissionDeadline must be within event date range.");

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
            var openingRound = await OpeningRound(eventId)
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

        /// <summary>
        /// Loads the round for a change. Refuses once its results are out, because the rules
        /// that produced them must stay readable next to them.
        /// </summary>
        private Task<ServiceResult> ChangeRoundAsync(
            Guid eventId, Guid roundId, Func<Round, Event, Task<ServiceResult>> change) =>
            LockedTransaction.RunAsync(_context, _logger, EventLock.ToChangeEvent(eventId), async () =>
            {
                var round = await _context.Rounds
                    .Include(r => r.Event)
                    .FirstOrDefaultAsync(r => r.EventId == eventId && r.RoundId == roundId);

                if (round == null)
                    return ServiceResult.NotFound("Round not found.");

                var over = EventRules.RefuseIfOver(round.Event.Status);
                if (over != null)
                    return over;

                return round.IsCompleted
                    ? ServiceResult.Conflict("RoundClosed", $"{round.RoundName} has closed, so it can no longer change.")
                    : await change(round, round.Event);
            });

        /// <summary>A running event can only end by closing a scored round, so one has to remain.</summary>
        private async Task<ServiceResult?> RefuseIfLastScoredRoundAsync(Round round, Event eventItem)
        {
            if (round.IsCalibration || eventItem.Status != EventStatus.Ongoing)
                return null;

            var another = await _context.Rounds.AnyAsync(r =>
                r.EventId == round.EventId && r.RoundId != round.RoundId && !r.IsCalibration && !r.IsCompleted);
            return another
                ? null
                : ServiceResult.Conflict(
                    "LastScoredRound", $"{round.RoundName} is the last scored round, and the running event needs one to end with.");
        }

        public Task<ServiceResult> UpdateRoundAsync(Guid eventId, Guid roundId, UpdateRoundRequest request) =>
            ChangeRoundAsync(eventId, roundId, (round, eventItem) => TryUpdateRoundAsync(round, eventItem, request));

        private async Task<ServiceResult> TryUpdateRoundAsync(Round round, Event eventItem, UpdateRoundRequest request)
        {
            if (request.SubmissionDeadline < eventItem.StartDate || request.SubmissionDeadline > eventItem.EndDate)
                return ServiceResult.BadRequest("SubmissionDeadline must be within event date range.");

            var rulesChange =
                request.RoundName != round.RoundName
                || request.RoundOrder != round.RoundOrder
                || request.MaxTeamsAdvancing != round.MaxTeamsAdvancing
                || request.PassThreshold != round.PassThreshold
                || request.IsCalibration != round.IsCalibration
                || request.PromptDocumentId != round.PromptDocumentId;

            if (rulesChange && await _context.Submissions.AnyAsync(s => s.RoundId == round.RoundId))
                return ServiceResult.BadRequest(
                    "After a submission has been made, only the submission deadline can be changed.");

            var refusal = request.RoundOrder == round.RoundOrder
                ? null
                : await RefuseOrderAsync(eventItem.EventId, request.RoundOrder, round.RoundId);
            if (refusal == null &&
                (request.RoundOrder != round.RoundOrder || request.IsCalibration != round.IsCalibration))
                refusal = await RefuseIfTeamsWouldSkipAsync(
                    eventItem.EventId, round.RoundId, request.RoundOrder, request.IsCalibration);
            if (refusal == null && request.IsCalibration)
                refusal = await RefuseIfLastScoredRoundAsync(round, eventItem);
            if (refusal != null)
                return refusal;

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

        public Task<ServiceResult> DeleteRoundAsync(Guid eventId, Guid roundId) =>
            ChangeRoundAsync(eventId, roundId, TryDeleteRoundAsync);

        private async Task<ServiceResult> TryDeleteRoundAsync(Round round, Event eventItem)
        {
            if (await _context.Submissions.AnyAsync(s => s.RoundId == round.RoundId))
                return ServiceResult.Conflict(
                    "RoundHasSubmissions", $"Teams have already submitted to {round.RoundName}, so it cannot be deleted.");

            var refusal = await RefuseIfLastScoredRoundAsync(round, eventItem);
            if (refusal != null)
                return refusal;

            // Its teams would otherwise be in no round and could never submit again.
            var newRoundId = await OpeningRound(eventItem.EventId)
                .Where(r => r.RoundId != round.RoundId && !r.IsCompleted)
                .Select(r => (Guid?)r.RoundId)
                .FirstOrDefaultAsync();
            await _context.Teams
                .Where(t => t.CurrentRoundId == round.RoundId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.CurrentRoundId, newRoundId));

            await _context.JudgeAssignments.Where(j => j.RoundId == round.RoundId).ExecuteDeleteAsync();
            await _context.Criteria.Where(c => c.RoundId == round.RoundId).ExecuteDeleteAsync();
            await _context.Rounds.Where(r => r.RoundId == round.RoundId).ExecuteDeleteAsync();

            return ServiceResult.OkMessage("Round deleted successfully.");
        }

        private sealed record Notice(List<Guid> UserIds, string Title, string Message, string Type);

        public async Task<ServiceResult> AdvanceRoundAsync(Guid? actorUserId, Guid roundId)
        {
            var notices = new List<Notice>();
            // Waits for scores and submissions being saved, and holds back new ones until the round is closed.
            var result = await LockedTransaction.RunAsync(_context, _logger, EventLock.ToChangeRound(roundId), async () =>
            {
                notices.Clear();
                var outcome = await TryAdvanceRoundAsync(roundId, notices);
                // In the same transaction, so results never exist without a record of who gave them.
                if (outcome.Outcome == ServiceOutcome.Ok)
                    await AuditClosingAsync(actorUserId, roundId);
                return outcome;
            });

            if (result.Outcome != ServiceOutcome.Ok)
                return result;

            // One at a time, so a notice that fails does not stop the others.
            foreach (var notice in notices)
                await AfterCommit.NotifyAsync(_context, _logger, () => _notificationService.CreateForUsersAsync(
                    notice.UserIds, notice.Title, notice.Message, notice.Type));

            return result;
        }

        private async Task AuditClosingAsync(Guid? actorUserId, Guid roundId)
        {
            var round = await _context.Rounds.Include(r => r.Event).SingleAsync(r => r.RoundId == roundId);
            var ended = round.Event.Status == EventStatus.Completed ? " and ended the event" : "";
            await _auditLogService.LogAsync(
                actorUserId, "close_round", "Round", roundId.ToString(),
                $"Closed {round.RoundName} of event {round.Event.EventName}{ended}.");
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

        /// <summary>
        /// Rounds close in order. Otherwise a team still in an earlier round would later move
        /// on to one that has closed, or be left without a rank when the final ends the event.
        /// </summary>
        private async Task<ServiceResult?> RefuseIfEarlierRoundIsOpenAsync(Round round)
        {
            // Even with nobody in it: the final score averages every scored round.
            var open = await _context.Rounds
                .Where(r => r.EventId == round.EventId && r.RoundOrder < round.RoundOrder &&
                            !r.IsCalibration && !r.IsCompleted)
                .OrderBy(r => r.RoundOrder)
                .Select(r => r.RoundName)
                .FirstOrDefaultAsync();
            if (open != null)
                return ServiceResult.Conflict(
                    "EarlierRoundOpen", $"{open} comes before this round and is still open. Close it first, or delete it if nobody uses it.");

            var behind = await _context.Teams
                .Where(t => t.Category.EventId == round.EventId &&
                            EventRules.Competing.Contains(t.Status) &&
                            (t.CurrentRound == null || t.CurrentRound.RoundOrder < round.RoundOrder))
                .OrderBy(t => t.TeamName)
                .Select(t => t.TeamName)
                .ToListAsync();

            return behind.Count == 0
                ? null
                : ServiceResult.Conflict(
                    "EarlierRoundOpen",
                    $"These teams are still in an earlier round: {string.Join(", ", behind)}. Close that round first, or reject them.");
        }

        /// <summary>Applies the results and stages the notices. The caller commits and sends them.</summary>
        private async Task<ServiceResult> TryAdvanceRoundAsync(Guid roundId, List<Notice> notices)
        {
            var currentRound = await _context.Rounds
                .Include(r => r.Event)
                .FirstOrDefaultAsync(r => r.RoundId == roundId);

            if (currentRound == null)
                return ServiceResult.NotFound("Round not found.");

            // Its results are out. Closing it again would judge a team that was not part of them.
            if (currentRound.IsCompleted)
                return ServiceResult.BadRequest("This round has already been closed.");

            var notOngoing = EventRules.RefuseUnlessOngoing(currentRound.Event.Status);
            if (notOngoing != null)
                return notOngoing;

            var nextRound = await _context.Rounds
                .Where(r => r.EventId == currentRound.EventId &&
                            r.RoundOrder > currentRound.RoundOrder &&
                            // Never advance teams into a practice round, or into one that has closed.
                            !r.IsCalibration && !r.IsCompleted)
                .OrderBy(r => r.RoundOrder)
                .FirstOrDefaultAsync();

            if (currentRound.IsCalibration)
                return await ClosePracticeRoundAsync(currentRound, nextRound, notices);

            // Closing early would eliminate teams that still have time to submit.
            if (DateTime.UtcNow <= currentRound.SubmissionDeadline)
                return ServiceResult.Conflict(
                    "SubmissionsOpen",
                    $"Teams can still submit to {currentRound.RoundName} until its deadline. To close it sooner, move the deadline first.");

            var leftBehind = await RefuseIfEarlierRoundIsOpenAsync(currentRound);
            if (leftBehind != null)
                return leftBehind;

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
                            item.Team.FinalPrize = string.IsNullOrWhiteSpace(matchedPrize.Amount)
                                ? matchedPrize.Title
                                : $"{matchedPrize.Title} ({matchedPrize.Amount})";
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
                            ? $"Congratulations! Your team {item.Team.TeamName} finished in the Top {rank} of the {item.CategoryName} track. You have won the prize: {item.Team.FinalPrize}."
                            : $"Your team {item.Team.TeamName} has completed the competition in the Top {rank} of the {item.CategoryName} track.";
                            
                            notices.Add(new Notice(
                                memberIds,
                                "Final Competition Results",
                                notificationMessage,
                                "competition_results"));
                        }
                    }
                }

                currentRound.Event.Status = EventStatus.Completed;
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
