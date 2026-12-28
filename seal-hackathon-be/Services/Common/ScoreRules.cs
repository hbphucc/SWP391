using SEAL.NET.Models.Entities;

namespace SEAL.NET.Services.Common
{
    /// <summary>
    /// How marks become a score and scores become an order. The ranking page, advancing
    /// a round and awarding prizes all use these, so they cannot disagree.
    /// </summary>
    public static class ScoreRules
    {
        /// <summary>
        /// Average over the judges who finalized. Drafts are left out: a half-filled form
        /// must not move a team. Zero when no judge has finalized. Needs Scores and their
        /// Criteria loaded.
        /// </summary>
        public static decimal SubmissionScore(Submission? submission)
        {
            if (submission == null) return 0m;

            return submission.Scores
                .Where(score => score.IsLocked)
                .GroupBy(score => score.JudgeId)
                .Select(judge => judge.Sum(WeightedMark))
                .DefaultIfEmpty(0m)
                .Average();
        }

        /// <summary>Average over the given rounds. A round without a submission counts as zero.</summary>
        public static decimal AverageAcrossRounds(Team team, IReadOnlyCollection<Round> rounds) =>
            rounds.Count == 0
                ? 0m
                : rounds.Average(round =>
                    SubmissionScore(team.Submissions.FirstOrDefault(s => s.RoundId == round.RoundId)));

        /// <summary>The round's own threshold, or 40% of its total criteria weight when it has none.</summary>
        public static decimal PassThreshold(Round round, decimal totalWeight) =>
            round.PassThreshold ?? totalWeight * 0.4m;

        /// <summary>False when every score in the round would be zero, whatever the judges give.</summary>
        public static bool CanGivePoints(IEnumerable<Criteria> criteria) =>
            criteria.Any(c => c.Weight > 0 && c.MaxScore > 0);

        /// <summary>
        /// Best score first, then the earlier submission. The team id settles what is left,
        /// so the same data always gives the same order. A missing submission goes last.
        /// </summary>
        public static IOrderedEnumerable<T> InRankOrder<T>(
            this IEnumerable<T> entries, Func<T, decimal> score, Func<T, DateTime?> submittedAt, Func<T, Guid> teamId) =>
            entries
                .OrderByDescending(score)
                .ThenBy(entry => submittedAt(entry) ?? DateTime.MaxValue)
                .ThenBy(teamId);

        public static decimal WeightedMark(Score score) =>
            score.Criteria == null
                ? 0m
                : WeightedMark(score.ScoreValue, score.Criteria.MaxScore, score.Criteria.Weight);

        /// <summary>One mark as a share of its maximum, times the criterion's weight.</summary>
        public static decimal WeightedMark(decimal mark, decimal maxScore, decimal weight) =>
            maxScore == 0 ? 0m : mark / maxScore * weight;
    }
}
