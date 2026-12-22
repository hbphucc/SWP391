using System.ComponentModel.DataAnnotations;
using SEAL.NET.Services.Common;

namespace SEAL.NET.DTOs.Audit
{
    public class AuditLogQuery : PageRequest
    {
        /// <summary>Matches the action, target type, details, or the actor's name or email.</summary>
        [MaxLength(100)]
        public string? Search { get; set; }

        [MaxLength(100)]
        public string? Action { get; set; }

        [MaxLength(100)]
        public string? EntityType { get; set; }

        /// <summary>Earliest time to include, in UTC.</summary>
        public DateTime? From { get; set; }
    }
}
