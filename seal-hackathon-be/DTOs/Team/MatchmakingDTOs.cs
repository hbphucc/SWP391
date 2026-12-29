using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.DTOs.Team
{
    public class CreateInvitationRequest
    {
        /// <summary>The team that invites. A user can be in one team per event.</summary>
        public Guid TeamId { get; set; }
        public Guid? InviteeUserId { get; set; }
        [MaxLength(256)]
        public string? StudentCodeOrEmail { get; set; }
        [MaxLength(500)]
        public string? Message { get; set; }
    }

    public class InvitationResponseDto
    {
        public Guid Id { get; set; }
        public Guid TeamId { get; set; }
        public string TeamName { get; set; } = string.Empty;
        /// <summary>Someone asking to join the team, rather than the team inviting them.</summary>
        public bool IsJoinRequest { get; set; }
        public Guid InviterUserId { get; set; }
        public string InviterUserName { get; set; } = string.Empty;
        public Guid InviteeUserId { get; set; }
        public string InviteeUserName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string? Message { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? RespondedAt { get; set; }
    }

    public class FreeAgentDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? StudentCode { get; set; }
        public string? SchoolName { get; set; }
        public string StudentType { get; set; } = string.Empty;
        /// <summary>From the user's own profile; null when they have not filled it in.</summary>
        public string? Role { get; set; }
        public List<string> Skills { get; set; } = [];
    }

    public class MatchmakingSuggestionDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        /// <summary>From the user's own profile; null when they have not filled it in.</summary>
        public string? Role { get; set; }
        public List<string> Skills { get; set; } = [];
        public List<string> MatchReasons { get; set; } = [];
    }

    public class RecruitingTeamDto
    {
        public Guid TeamId { get; set; }
        public string TeamName { get; set; } = string.Empty;
        public string CategoryName { get; set; } = string.Empty;
        public string LeaderName { get; set; } = string.Empty;
        public int MemberCount { get; set; }
        public List<string> Members { get; set; } = [];
        public bool HasPendingRequest { get; set; }
    }
}
