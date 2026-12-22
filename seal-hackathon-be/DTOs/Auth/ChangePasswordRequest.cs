using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.DTOs.Auth
{
    public class ChangePasswordRequest
    {
        [Required]
        [MaxLength(128)]
        public string CurrentPassword { get; set; } = string.Empty;

        [Required]
        [MinLength(6)]
        [MaxLength(128)]
        public string NewPassword { get; set; } = string.Empty;
    }
}
