using SEAL.NET.Models.Enums;
using System;
using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.Models.Entities
{
    /// <summary>
    /// An invitation from a team, or someone's own request to join one. A request is answered
    /// by whoever leads the team at that moment.
    /// </summary>
    public class TeamInvitation
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public Guid TeamId { get; set; }
        public Team Team { get; set; } = null!;

        public Guid InviterUserId { get; set; }
        public ApplicationUser InviterUser { get; set; } = null!;

        public Guid InviteeUserId { get; set; }
        public ApplicationUser InviteeUser { get; set; } = null!;

        /// <summary>
        /// Who joins the team if the answer is yes: the invitee, or the sender of a join
        /// request. Stored, because the leader of the team can change in the meantime.
        /// </summary>
        public required Guid JoiningUserId { get; set; }

        /// <summary>Not a column. In a query, compare the two ids.</summary>
        public bool IsJoinRequest => JoiningUserId == InviterUserId;

        public InvitationStatus Status { get; set; } = InvitationStatus.Pending;

        [MaxLength(500)]
        public string? Message { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public DateTime? RespondedAt { get; set; }
    }
}
