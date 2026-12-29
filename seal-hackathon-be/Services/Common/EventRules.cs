using SEAL.NET.Models.Enums;

namespace SEAL.NET.Services.Common
{
    /// <summary>What an event's status allows. See docs/BUSINESS_RULES.md.</summary>
    public static class EventRules
    {
        public const int MinTeamSize = 3;

        public const int MaxTeamSize = 5;

        /// <summary>Teams that are still competing, so the event has no result yet.</summary>
        public static readonly TeamStatus[] Competing = [TeamStatus.Approved, TeamStatus.Active];

        /// <summary>For submitting, scoring and closing a round.</summary>
        public static ServiceResult? RefuseUnlessOngoing(EventStatus status) => status switch
        {
            EventStatus.Ongoing => null,
            EventStatus.Completed or EventStatus.Cancelled => RefuseIfOver(status),
            _ => ServiceResult.Conflict("EventNotStarted", "This event has not started yet.")
        };

        /// <summary>For changing the rounds or the teams. What happened in the event stays as it was.</summary>
        public static ServiceResult? RefuseIfOver(EventStatus status) => status switch
        {
            EventStatus.Completed => ServiceResult.Conflict("EventEnded", "This event has ended, so this can no longer change."),
            EventStatus.Cancelled => ServiceResult.Conflict("EventCancelled", "This event was cancelled, so this can no longer change."),
            _ => null
        };
    }
}
