using System.ComponentModel.DataAnnotations;
using SEAL.NET.Models.Enums;

namespace SEAL.NET.DTOs.Auth
{
    public class RegisterRequest
    {
        [Required]
        [MaxLength(100)]
        public string FullName { get; set; } = string.Empty;

        [Required]
        [EmailAddress]
        [MaxLength(256)]
        public string Email { get; set; } = string.Empty;

        [Required]
        [MinLength(6)]
        [MaxLength(128)]
        public string Password { get; set; } = string.Empty;

        [Required]
        [EnumDataType(typeof(StudentType))]
        public StudentType StudentType { get; set; }

        [Required]
        [MaxLength(50)]
        public string StudentCode { get; set; } = string.Empty;

        [MaxLength(150)]
        public string? SchoolName { get; set; }

        [Required]
        [Phone]
        [MaxLength(30)]
        public string PhoneNumber { get; set; } = string.Empty;

        [Required]
        [MaxLength(20)]
        public string DeveloperRole { get; set; } = string.Empty;

        [Required]
        [MinLength(1, ErrorMessage = "Select at least one programming language or technology.")]
        public List<string> ProgrammingLanguages { get; set; } = new();
    }
}
