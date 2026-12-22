using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.DTOs.Auth
{
    public class LoginRequest
    {
        [MaxLength(256)]
        [Required, EmailAddress] public string Email { get; set; } = string.Empty;
        [MaxLength(128)]
        [Required] public string Password { get; set; } = string.Empty;
    }
}
