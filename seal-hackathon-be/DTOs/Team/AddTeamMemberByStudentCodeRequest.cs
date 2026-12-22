using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.DTOs.Team
{
    public class AddTeamMemberByStudentCodeRequest
    {
        [Required]
        [MaxLength(256)]
        public string StudentCodeOrEmail { get; set; } = string.Empty;
    }
}
