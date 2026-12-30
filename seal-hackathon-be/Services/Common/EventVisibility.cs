using System.Security.Claims;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;

namespace SEAL.NET.Services.Common
{
    /// <summary>
    /// Who may see an event that is still a draft or was cancelled. Its rounds, criteria,
    /// categories, prizes and rankings follow the same rule, or they would give the event away.
    /// </summary>
    public static class EventVisibility
    {
        public static bool SeesNonPublicEvents(this ClaimsPrincipal user) =>
            user.IsInRole("Admin") || user.IsInRole("Judge") || user.IsInRole("Mentor");

        public static IQueryable<Event> VisibleTo(this IQueryable<Event> events, bool includeNonPublic) =>
            events.Where(e => includeNonPublic ||
                (e.Status != EventStatus.Draft && e.Status != EventStatus.Cancelled));
    }
}
