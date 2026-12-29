using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.Models.Entities
{
    public class Submission
    {
        public Guid SubmissionId { get; set; } = Guid.NewGuid();
        public string Title { get; set; } = string.Empty;

        [MaxLength(500)]
        public string? FileUrl { get; set; }

        [MaxLength(500)]
        public string? RepositoryUrl { get; set; }

        [MaxLength(500)]
        public string? DemoUrl { get; set; }

        [MaxLength(500)]
        public string? SlideUrl { get; set; }

        public DateTime SubmittedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Goes up each time the team changes the project. A mark counts only for the
        /// revision the judge had open, see <see cref="Score.SubmissionRevision"/>.
        /// </summary>
        public int Revision { get; set; } = 1;

        public Guid RoundId { get; set; }
        public Round Round { get; set; } = null!;

        public Guid TeamId { get; set; }
        public Team Team { get; set; } = null!;

        public List<Score> Scores { get; set; } = [];
    }
}
