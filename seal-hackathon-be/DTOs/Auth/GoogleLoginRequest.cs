using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.DTOs.Auth
{
    public class GoogleLoginRequest
    {
        [Required]
        [MaxLength(4096)]
        public string IdToken { get; set; } = string.Empty;
    }
}
