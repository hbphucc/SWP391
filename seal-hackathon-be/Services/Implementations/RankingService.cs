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
        private readonly ApplicationDbContext _context;

        public RankingService(ApplicationDbContext context)
        {
            _context = context;
        }

        private sealed record RankedTeam(
            Guid TeamId,
            string TeamName,
            string CategoryName,
            string Status,
            string? CurrentRoundName,
            int? FinalRank,
            string? FinalPrize,
            string? EliminationReason,
            DateTime? EliminatedAt)
        {
            public List<Project> Projects { get; init; } = [];

            public decimal ScoreIn(Guid roundId) =>
                ScoreRules.SubmissionScore(Projects.Find(p => p.RoundId == roundId)?.FinalMarks ?? []);

            public decimal AverageAcross(IReadOnlyCollection<Round> rounds) =>
                ScoreRules.AverageAcrossRounds(rounds, round => ScoreIn(round.RoundId));

            public List<Round> SubmittedTo(IEnumerable<Round> rounds) =>
                rounds.Where(round => Projects.Exists(p => p.RoundId == round.RoundId)).ToList();

            /// <summary>
            /// Null for a team that never submitted, which the order puts last. Practice rounds do
            /// not count here, as they do not count in the score.
            /// </summary>
            public DateTime? LastSubmittedAt(IReadOnlyCollection<Round> scoredRounds) =>
                Projects
                    .Where(p => scoredRounds.Any(round => round.RoundId == p.RoundId))
                    .Max(p => (DateTime?)p.SubmittedAt);
        }

        private sealed record Project(Guid SubmissionId, Guid TeamId, Guid RoundId, DateTime SubmittedAt, List<Mark> FinalMarks);

        /// <summary>
        /// Anyone can open a ranking, so only what it shows is read. Whole teams, criteria and
        /// the judges' comments, repeated for every mark, were most of the work before.
        /// </summary>
        private async Task<List<RankedTeam>> LoadTeamsAsync(IQueryable<Team> teams)
        {
            var rows = await teams
                .Select(t => new
                {
                    t.TeamId,
                    t.TeamName,
                    t.Category.CategoryName,
                    t.Status,
                    CurrentRoundName = t.CurrentRound == null ? null : t.CurrentRound.RoundName,
                    t.FinalRank,
                    t.FinalPrize,
                    t.EliminationReason,
                    t.EliminatedAt
                })
                .ToListAsync();

            var projects = await teams
                .SelectMany(t => t.Submissions)
                .Select(s => new Project(
                    s.SubmissionId, s.TeamId, s.RoundId, s.SubmittedAt,
                    s.Scores
                        .Where(score => score.IsLocked)
                        .Select(score => new Mark(
                            score.JudgeId, score.ScoreValue, score.Criteria!.MaxScore, score.Criteria.Weight))
                        .ToList()))
                .ToListAsync();
            var projectsOf = projects.ToLookup(p => p.TeamId);

            return rows.ConvertAll(t => new RankedTeam(
                t.TeamId, t.TeamName, t.CategoryName, t.Status.ToString(), t.CurrentRoundName,
                t.FinalRank, t.FinalPrize, t.EliminationReason, t.EliminatedAt)
            {
                Projects = projectsOf[t.TeamId].ToList()
            });
        }

        public Task<object> GetRoundRankingAsync(Guid roundId, bool includeNonPublic) =>
            RoundRankingAsync(roundId, includeNonPublic, t => true);

        public Task<object> GetCategoryRoundRankingAsync(Guid categoryId, Guid roundId, bool includeNonPublic) =>
            RoundRankingAsync(roundId, includeNonPublic, t => t.CategoryId == categoryId);

        /// <summary>The teams that submitted to the round. The last round shows the final scores.</summary>
        private async Task<object> RoundRankingAsync(Guid roundId, bool includeNonPublic, Expression<Func<Team, bool>> scope)
        {
            var rounds = await _context.Events.VisibleTo(includeNonPublic).AsNoTracking()
                .Where(e => e.Rounds.Any(r => r.RoundId == roundId))
                .SelectMany(e => e.Rounds)
                .ToListAsync();
            var currentRound = rounds.Find(r => r.RoundId == roundId);
            if (currentRound == null) return new List<object>();

            // Practice rounds would drag every final score toward the warm-up.
            var scoredRounds = rounds.Where(r => !r.IsCalibration).ToList();
            var isFinalRound = !scoredRounds.Exists(r => r.RoundOrder > currentRound.RoundOrder);

            // The same rule advances a round, so the page can colour scores against the real bar.
            var totalWeight = await _context.Criteria.Where(c => c.RoundId == roundId).SumAsync(c => c.Weight);
            var passThreshold = ScoreRules.PassThreshold(currentRound, totalWeight);

            var teams = await LoadTeamsAsync(_context.Teams
                .Where(scope)
                .Where(t => t.Submissions.Any(s => s.RoundId == roundId)));

            return teams
                .Select(team => (
                    Team: team,
                    Project: team.Projects.Find(p => p.RoundId == roundId)!,
                    Score: isFinalRound ? team.AverageAcross(scoredRounds) : team.ScoreIn(roundId)))
                // Teams and projects are read one after the other, and an admin can delete the event in between.
                .Where(x => x.Project != null)
                .InRankOrder(x => x.Score, x => x.Project.SubmittedAt, x => x.Team.TeamId)
                .Select((x, index) => new
                {
                    rank = index + 1,
                    x.Project.SubmissionId,
                    teamId = x.Team.TeamId,
                    teamName = x.Team.TeamName,
                    categoryName = x.Team.CategoryName,
                    status = x.Team.Status,
                    currentRoundName = x.Team.CurrentRoundName,
                    finalRank = x.Team.FinalRank,
                    finalPrize = x.Team.FinalPrize,
                    eliminationReason = x.Team.EliminationReason,
                    eliminatedAt = x.Team.EliminatedAt,
                    totalScore = x.Score,
                    passThreshold,
                    submittedAt = x.Project.SubmittedAt
                });
        }

        public Task<object> GetEventOverallRankingAsync(Guid eventId, bool includeNonPublic) =>
            OverallRankingAsync(eventId, includeNonPublic, t => true);

        public Task<object> GetCategoryEventOverallRankingAsync(Guid categoryId, Guid eventId, bool includeNonPublic) =>
            OverallRankingAsync(eventId, includeNonPublic, t => t.CategoryId == categoryId);

        private IQueryable<Team> TeamsIn(Guid eventId, bool includeNonPublic) =>
            _context.Events.VisibleTo(includeNonPublic)
                .Where(e => e.EventId == eventId)
                .SelectMany(e => e.Categories)
                .SelectMany(c => c.Teams);

        private async Task<object> OverallRankingAsync(Guid eventId, bool includeNonPublic, Expression<Func<Team, bool>> scope)
        {
            var scoredRounds = await _context.Rounds.AsNoTracking()
                .Where(r => r.EventId == eventId && !r.IsCalibration)
                .ToListAsync();
            var teams = await LoadTeamsAsync(TeamsIn(eventId, includeNonPublic).Where(scope));

            return teams
                .Select(team => (
                    Team: team,
                    Score: team.AverageAcross(scoredRounds),
                    SubmittedAt: team.LastSubmittedAt(scoredRounds)))
                .InRankOrder(x => x.Score, x => x.SubmittedAt, x => x.Team.TeamId)
                .Select((x, index) => new
                {
                    rank = index + 1,
                    SubmissionId = x.Team.TeamId,
                    teamId = x.Team.TeamId,
                    teamName = x.Team.TeamName,
                    categoryName = x.Team.CategoryName,
                    status = x.Team.Status,
                    currentRoundName = x.Team.CurrentRoundName,
                    finalRank = x.Team.FinalRank,
                    finalPrize = x.Team.FinalPrize,
                    eliminationReason = x.Team.EliminationReason,
                    eliminatedAt = x.Team.EliminatedAt,
                    submittedRounds = x.Team.SubmittedTo(scoredRounds).Count,
                    totalRounds = scoredRounds.Count,
                    totalScore = x.Score,
                    submittedAt = x.SubmittedAt
                });
        }

        public async Task<object> GetEventReportAsync(Guid eventId, bool includeNonPublic)
        {
            var scoredRounds = await _context.Rounds.AsNoTracking()
                .Where(r => r.EventId == eventId && !r.IsCalibration)
                .OrderBy(r => r.RoundOrder)
                .ToListAsync();
            var teams = await LoadTeamsAsync(TeamsIn(eventId, includeNonPublic));

            return teams
                .Select(team => (
                    Team: team,
                    Score: team.AverageAcross(scoredRounds),
                    SubmittedAt: team.LastSubmittedAt(scoredRounds)))
                .InRankOrder(x => x.Score, x => x.SubmittedAt, x => x.Team.TeamId)
                .Select((x, index) => new
                {
                    reportRank = index + 1,
                    teamId = x.Team.TeamId,
                    teamName = x.Team.TeamName,
                    categoryName = x.Team.CategoryName,
                    status = x.Team.Status,
                    currentRoundName = x.Team.CurrentRoundName,
                    finalRank = x.Team.FinalRank,
                    finalPrize = x.Team.FinalPrize,
                    eliminationReason = x.Team.EliminationReason,
                    eliminatedAt = x.Team.EliminatedAt,
                    submittedRounds = x.Team.SubmittedTo(scoredRounds).Count,
                    submittedRoundNames = string.Join("; ", x.Team.SubmittedTo(scoredRounds)
                        .Select(round => round.RoundName)
                        .Where(name => !string.IsNullOrWhiteSpace(name))
                        .Distinct()),
                    totalRounds = scoredRounds.Count,
                    averageScore = x.Score,
                    lastSubmittedAt = x.SubmittedAt
                });
        }
    }
}
