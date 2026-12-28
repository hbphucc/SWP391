using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class RankingService : IRankingService
    {
        private static readonly TeamStatus[] RankableTeamStatuses =
        [
            TeamStatus.Pending,
            TeamStatus.Approved,
            TeamStatus.Active,
            TeamStatus.Champion,
            TeamStatus.Eliminated,
            TeamStatus.Rejected,
            TeamStatus.Withdrawn
        ];

        private readonly ApplicationDbContext _context;

        public RankingService(ApplicationDbContext context)
        {
            _context = context;
        }

        /// <summary>
        /// The score a team must reach to pass this round — the same rule
        /// RoundService.AdvanceRoundAsync applies when it advances or eliminates.
        /// Exposed on every ranking row so the UI can colour scores against the real
        /// bar instead of guessing at a hard-coded one.
        /// </summary>
        private async Task<decimal> GetPassThresholdAsync(Round round)
        {
            var weightSum = await _context.Criteria
                .Where(c => c.RoundId == round.RoundId)
                .SumAsync(c => (decimal?)c.Weight) ?? 0m;

            return ScoreRules.PassThreshold(round, weightSum);
        }

        public async Task<object> GetRoundRankingAsync(Guid roundId)
        {
            var currentRound = await _context.Rounds.Include(r => r.Event).FirstOrDefaultAsync(r => r.RoundId == roundId);
            if (currentRound == null) return new List<object>();
            var isFinalRound = !await _context.Rounds.AnyAsync(r => r.EventId == currentRound.EventId && r.RoundOrder > currentRound.RoundOrder && !r.IsCalibration);
            var passThreshold = await GetPassThresholdAsync(currentRound);

            if (isFinalRound)
            {
                var allRounds = await _context.Rounds
                    // Calibration rounds are practice; averaging them in would drag
                    // every team's final score toward their warm-up performance.
                    .Where(r => r.EventId == currentRound.EventId && !r.IsCalibration)
                    .ToListAsync();

                var submissions = await _context.Submissions
                    .Include(s => s.Team)
                        .ThenInclude(t => t!.Category)
                    .Include(s => s.Team)
                        .ThenInclude(t => t!.CurrentRound)
                    .Include(s => s.Team)
                        .ThenInclude(t => t!.Submissions)
                            .ThenInclude(sub => sub.Scores)
                                .ThenInclude(sc => sc.Criteria)
                    .Where(s =>
                        s.RoundId == roundId &&
                        s.Team != null &&
                        RankableTeamStatuses.Contains(s.Team.Status))
                    .ToListAsync();

                var teamResults = new List<dynamic>();

                foreach (var sub in submissions)
                {
                    var team = sub.Team;
                    if (team == null) continue;

                    var averageScore = ScoreRules.AverageAcrossRounds(team, allRounds);

                    teamResults.Add(new
                    {
                        sub.SubmissionId,
                        teamId = team.TeamId,
                        teamName = team.TeamName,
                        categoryName = team.Category?.CategoryName ?? string.Empty,
                        status = team.Status.ToString(),
                        currentRoundName = team.CurrentRound?.RoundName,
                        finalRank = team.FinalRank,
                        finalPrize = team.FinalPrize,
                        eliminationReason = team.EliminationReason,
                        eliminatedAt = team.EliminatedAt,
                        totalScore = averageScore,
                        submittedAt = sub.SubmittedAt
                    });
                }

                var sortedResults = teamResults
                    .InRankOrder(x => x.totalScore, x => x.submittedAt, x => x.teamId)
                    .ToList();

                return sortedResults.Select((r, index) => new
                {
                    rank = index + 1,
                    r.SubmissionId,
                    r.teamId,
                    r.teamName,
                    r.categoryName,
                    r.status,
                    r.currentRoundName,
                    r.finalRank,
                    r.finalPrize,
                    r.eliminationReason,
                    r.eliminatedAt,
                    r.totalScore,
                    passThreshold,
                    r.submittedAt
                });
            }
            else
            {
                var submissions = await _context.Submissions
                    .Include(s => s.Team)
                        .ThenInclude(t => t!.Category)
                    .Include(s => s.Team)
                        .ThenInclude(t => t!.CurrentRound)
                    .Include(s => s.Scores)
                        .ThenInclude(sc => sc.Criteria)
                    .Where(s =>
                        s.RoundId == roundId &&
                        s.Team != null &&
                        RankableTeamStatuses.Contains(s.Team.Status))
                    .ToListAsync();

                var teamResults = submissions.Select(s => new
                {
                    s.SubmissionId,
                    teamId = s.Team!.TeamId,
                    teamName = s.Team.TeamName,
                    categoryName = s.Team.Category?.CategoryName ?? string.Empty,
                    status = s.Team.Status.ToString(),
                    currentRoundName = s.Team.CurrentRound?.RoundName,
                    finalRank = s.Team.FinalRank,
                    finalPrize = s.Team.FinalPrize,
                    eliminationReason = s.Team.EliminationReason,
                    eliminatedAt = s.Team.EliminatedAt,
                    totalScore = ScoreRules.SubmissionScore(s),
                    submittedAt = s.SubmittedAt
                })
                .InRankOrder(x => x.totalScore, x => x.submittedAt, x => x.teamId)
                .ToList();

                return teamResults.Select((r, index) => new
                {
                    rank = index + 1,
                    r.SubmissionId,
                    r.teamId,
                    r.teamName,
                    r.categoryName,
                    r.status,
                    r.currentRoundName,
                    r.finalRank,
                    r.finalPrize,
                    r.eliminationReason,
                    r.eliminatedAt,
                    r.totalScore,
                    passThreshold,
                    r.submittedAt
                });
            }
        }

        public async Task<object> GetCategoryRoundRankingAsync(Guid categoryId, Guid roundId)
        {
            var currentRound = await _context.Rounds.Include(r => r.Event).FirstOrDefaultAsync(r => r.RoundId == roundId);
            if (currentRound == null) return new List<object>();
            var isFinalRound = !await _context.Rounds.AnyAsync(r => r.EventId == currentRound.EventId && r.RoundOrder > currentRound.RoundOrder && !r.IsCalibration);
            var passThreshold = await GetPassThresholdAsync(currentRound);

            if (isFinalRound)
            {
                var allRounds = await _context.Rounds
                    // Calibration rounds are practice; averaging them in would drag
                    // every team's final score toward their warm-up performance.
                    .Where(r => r.EventId == currentRound.EventId && !r.IsCalibration)
                    .ToListAsync();

                var submissions = await _context.Submissions
                    .Include(s => s.Team)
                        .ThenInclude(t => t!.CurrentRound)
                    .Include(s => s.Team)
                        .ThenInclude(t => t!.Submissions)
                            .ThenInclude(sub => sub.Scores)
                                .ThenInclude(sc => sc.Criteria)
                    .Where(s =>
                        s.RoundId == roundId &&
                        s.Team != null &&
                        s.Team.CategoryId == categoryId &&
                        RankableTeamStatuses.Contains(s.Team.Status))
                    .ToListAsync();

                var teamResults = new List<dynamic>();

                foreach (var sub in submissions)
                {
                    var team = sub.Team;
                    if (team == null) continue;

                    var averageScore = ScoreRules.AverageAcrossRounds(team, allRounds);

                    teamResults.Add(new
                    {
                        sub.SubmissionId,
                        teamId = team.TeamId,
                        teamName = team.TeamName,
                        status = team.Status.ToString(),
                        currentRoundName = team.CurrentRound?.RoundName,
                        finalRank = team.FinalRank,
                        finalPrize = team.FinalPrize,
                        eliminationReason = team.EliminationReason,
                        eliminatedAt = team.EliminatedAt,
                        totalScore = averageScore,
                        submittedAt = sub.SubmittedAt
                    });
                }

                var sortedResults = teamResults
                    .InRankOrder(x => x.totalScore, x => x.submittedAt, x => x.teamId)
                    .ToList();

                return sortedResults.Select((r, index) => new
                {
                    rank = index + 1,
                    r.SubmissionId,
                    r.teamId,
                    r.teamName,
                    r.status,
                    r.currentRoundName,
                    r.finalRank,
                    r.finalPrize,
                    r.eliminationReason,
                    r.eliminatedAt,
                    r.totalScore,
                    passThreshold,
                    r.submittedAt
                });
            }
            else
            {
                var submissions = await _context.Submissions
                    .Include(s => s.Team)
                        .ThenInclude(t => t!.CurrentRound)
                    .Include(s => s.Scores)
                        .ThenInclude(sc => sc.Criteria)
                    .Where(s =>
                        s.RoundId == roundId &&
                        s.Team != null &&
                        s.Team.CategoryId == categoryId &&
                        RankableTeamStatuses.Contains(s.Team.Status))
                    .ToListAsync();

                var teamResults = submissions.Select(s => new
                {
                    s.SubmissionId,
                    teamId = s.Team!.TeamId,
                    teamName = s.Team.TeamName,
                    status = s.Team.Status.ToString(),
                    currentRoundName = s.Team.CurrentRound?.RoundName,
                    finalRank = s.Team.FinalRank,
                    finalPrize = s.Team.FinalPrize,
                    eliminationReason = s.Team.EliminationReason,
                    eliminatedAt = s.Team.EliminatedAt,
                    totalScore = ScoreRules.SubmissionScore(s),
                    submittedAt = s.SubmittedAt
                })
                .InRankOrder(x => x.totalScore, x => x.submittedAt, x => x.teamId)
                .ToList();

                return teamResults.Select((r, index) => new
                {
                    rank = index + 1,
                    r.SubmissionId,
                    r.teamId,
                    r.teamName,
                    r.status,
                    r.currentRoundName,
                    r.finalRank,
                    r.finalPrize,
                    r.eliminationReason,
                    r.eliminatedAt,
                    r.totalScore,
                    passThreshold,
                    r.submittedAt
                });
            }
        }

        public Task<object> GetEventOverallRankingAsync(Guid eventId) =>
            OverallRankingAsync(eventId, t => t.Category.EventId == eventId);

        public Task<object> GetCategoryEventOverallRankingAsync(Guid categoryId, Guid eventId) =>
            OverallRankingAsync(eventId, t => t.CategoryId == categoryId);

        private async Task<object> OverallRankingAsync(Guid eventId, Expression<Func<Team, bool>> scope)
        {
            var allRounds = await _context.Rounds
                .Where(r => r.EventId == eventId && !r.IsCalibration)
                .ToListAsync();

            var teams = await _context.Teams
                .Include(t => t.Category)
                .Include(t => t.CurrentRound)
                .Include(t => t.Submissions)
                    .ThenInclude(s => s.Scores)
                        .ThenInclude(sc => sc.Criteria)
                .Where(scope)
                .Where(t => RankableTeamStatuses.Contains(t.Status))
                .ToListAsync();

            var teamResults = new List<dynamic>();

            foreach (var team in teams)
            {
                var averageScore = ScoreRules.AverageAcrossRounds(team, allRounds);

                teamResults.Add(new
                {
                    SubmissionId = team.TeamId,
                    teamId = team.TeamId,
                    teamName = team.TeamName,
                    categoryName = team.Category?.CategoryName ?? string.Empty,
                    status = team.Status.ToString(),
                    currentRoundName = team.CurrentRound?.RoundName,
                    finalRank = team.FinalRank,
                    finalPrize = team.FinalPrize,
                    eliminationReason = team.EliminationReason,
                    eliminatedAt = team.EliminatedAt,
                    submittedRounds = team.Submissions.Select(s => s.RoundId).Distinct().Count(),
                    totalRounds = allRounds.Count,
                    totalScore = averageScore,
                    submittedAt = LastSubmittedAt(team, allRounds)
                });
            }

            var sortedResults = teamResults
                .InRankOrder(x => x.totalScore, x => x.submittedAt, x => x.teamId)
                .ToList();

            return sortedResults.Select((r, index) => new
            {
                rank = index + 1,
                r.SubmissionId,
                r.teamId,
                r.teamName,
                r.categoryName,
                r.status,
                r.currentRoundName,
                r.finalRank,
                r.finalPrize,
                r.eliminationReason,
                r.eliminatedAt,
                r.submittedRounds,
                r.totalRounds,
                r.totalScore,
                r.submittedAt
            });
        }

        /// <summary>
        /// Null for a team that never submitted, which the order puts last. Practice rounds do
        /// not count here, as they do not count in the score.
        /// </summary>
        private static DateTime? LastSubmittedAt(Team team, List<Round> scoredRounds) =>
            team.Submissions
                .Where(s => scoredRounds.Any(round => round.RoundId == s.RoundId))
                .Max(s => (DateTime?)s.SubmittedAt);

        public async Task<object> GetEventReportAsync(Guid eventId)
        {
            var eventItem = await _context.Events.FindAsync(eventId);
            var allRounds = await _context.Rounds.AsNoTracking()
                .Where(r => r.EventId == eventId && !r.IsCalibration)
                .OrderBy(r => r.RoundOrder)
                .ToListAsync();
            var isCompleted = (eventItem != null && eventItem.Status == EventStatus.Completed) || (allRounds.Count > 0 && allRounds.All(r => r.IsCompleted));

            var teams = await _context.Teams.AsNoTracking()
                .Include(t => t.Category)
                .Include(t => t.CurrentRound)
                .Include(t => t.Submissions)
                    .ThenInclude(s => s.Round)
                .Include(t => t.Submissions)
                    .ThenInclude(s => s.Scores)
                        .ThenInclude(sc => sc.Criteria)
                .Where(t => t.Category.EventId == eventId)
                .ToListAsync();

            var rows = teams
                .Select(team =>
                {
                    return new
                    {
                        teamId = team.TeamId,
                        teamName = team.TeamName,
                        categoryName = team.Category?.CategoryName ?? string.Empty,
                        status = team.Status.ToString(),
                        currentRoundName = team.CurrentRound?.RoundName,
                        finalRank = team.FinalRank,
                        finalPrize = team.FinalPrize,
                        eliminationReason = team.EliminationReason,
                        eliminatedAt = team.EliminatedAt,
                        submittedRounds = team.Submissions.Select(s => s.RoundId).Distinct().Count(),
                        submittedRoundNames = string.Join("; ", team.Submissions
                            .OrderBy(s => s.Round?.RoundOrder ?? int.MaxValue)
                            .Select(s => s.Round?.RoundName)
                            .Where(name => !string.IsNullOrWhiteSpace(name))
                            .Distinct()),
                        totalRounds = allRounds.Count,
                        averageScore = ScoreRules.AverageAcrossRounds(team, allRounds),
                        lastSubmittedAt = LastSubmittedAt(team, allRounds)
                    };
                })
                .InRankOrder(row => row.averageScore, row => row.lastSubmittedAt, row => row.teamId)
                .ToList();

            return rows.Select((row, index) => new
            {
                reportRank = index + 1,
                row.teamId,
                row.teamName,
                row.categoryName,
                row.status,
                row.currentRoundName,
                row.finalRank,
                row.finalPrize,
                row.eliminationReason,
                row.eliminatedAt,
                row.submittedRounds,
                row.submittedRoundNames,
                row.totalRounds,
                row.averageScore,
                row.lastSubmittedAt
            });
        }
    }
}
