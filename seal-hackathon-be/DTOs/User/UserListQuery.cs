using System.ComponentModel.DataAnnotations;
using SEAL.NET.Services.Common;

namespace SEAL.NET.DTOs.User
{
    public class UserListQuery : PageRequest
    {
        /// <summary>Matches name, email or student code.</summary>
        [MaxLength(100)]
        public string? Search { get; set; }

        /// <summary>Leave out to get approved and pending accounts together.</summary>
        public bool? Approved { get; set; }
    }
}
