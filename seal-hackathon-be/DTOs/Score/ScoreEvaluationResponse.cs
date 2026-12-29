namespace SEAL.NET.DTOs.Score
{
    public class ScoreEvaluationResponse
    {
        public Guid SubmissionId { get; set; }
        public string? RepositoryUrl { get; set; }
        public string? DemoUrl { get; set; }
        public string? SlideUrl { get; set; }
        public DateTime SubmittedAt { get; set; }

        /// <summary>Send this back when saving, so the marks are for the project shown here.</summary>
        public int SubmissionRevision { get; set; }

        /// <summary>
        /// The judge has a draft for an earlier revision. Its marks are left out and have to
        /// be given again; its comments are kept for the judge to check.
        /// </summary>
        public bool HasOutdatedDraft { get; set; }

        public EvaluationTeamDto? Team { get; set; }
        public EvaluationRoundDto? Round { get; set; }

        public bool IsLocked { get; set; }
        public List<CriterionScoreItemDto> Criteria { get; set; } = [];
    }

    public class EvaluationTeamDto
    {
        public Guid TeamId { get; set; }
        public string TeamName { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
    }

    public class EvaluationRoundDto
    {
        public Guid RoundId { get; set; }
        public string RoundName { get; set; } = string.Empty;

        /// <summary>The results are out, so scores can no longer be added or changed.</summary>
        public bool IsClosed { get; set; }

        /// <summary>
        /// Score the team must reach to pass this round, on the same 0..(weight total)
        /// scale as the weighted total shown to the judge. Lets the UI colour that
        /// total against the real bar instead of a hard-coded one.
        /// </summary>
        public decimal PassThreshold { get; set; }
    }

    public class CriterionScoreItemDto
    {
        public Guid CriteriaId { get; set; }
        public string CriteriaName { get; set; } = string.Empty;
        public string? Description { get; set; }
        public decimal Weight { get; set; }
        public decimal MaxScore { get; set; }

        /// <summary>Current judge's score for this criterion, null if not yet scored.</summary>
        public decimal? ScoreValue { get; set; }
        /// <summary>Current judge's comment for this criterion.</summary>
        public string? Comment { get; set; }
    }
}
