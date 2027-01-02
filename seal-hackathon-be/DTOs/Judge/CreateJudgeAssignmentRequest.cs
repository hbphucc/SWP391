using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.DTOs.Judge
{
    public class CreateJudgeAssignmentRequest
    {
        [Required]
        public Guid JudgeId { get; set; }

        [Required]
        public Guid RoundId { get; set; }

        [Required]
        public Guid CategoryId { get; set; }

        public List<Guid> TeamIds { get; set; } = [];

        /// <summary>
        /// The <c>assignmentIds</c> this judge had on the screen being saved, or an empty list
        /// for none. Saving replaces them, so it is refused when they are no longer the same.
        /// </summary>
        [Required]
        public List<Guid>? ExpectedAssignmentIds { get; set; }
    }
}