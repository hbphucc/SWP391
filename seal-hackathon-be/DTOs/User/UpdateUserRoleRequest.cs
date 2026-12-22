using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.DTOs.User
{
    public class UpdateUserRoleRequest
    {
        [Required]
        [MaxLength(20)]
        public string Role { get; set; } = string.Empty;
    }
}
