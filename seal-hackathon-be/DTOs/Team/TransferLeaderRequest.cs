using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.DTOs.Team
{
    public class TransferLeaderRequest
    {
        [Required]
        [MaxLength(256)]
        public string NewLeaderStudentCodeOrEmail { get; set; } = string.Empty;
    }
}
