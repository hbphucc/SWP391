using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.Models.Enums;

namespace SEAL.NET.Services.Common
{
    public static class JoiningATeam
    {
        /// <summary>Why nobody can join a team in this category now, or <c>null</c> when they can.</summary>
        public static async Task<ServiceResult?> RefuseUnlessRegistrationOpenAsync(ApplicationDbContext db, Guid categoryId)
        {
            var eventItem = await db.Categories
                .Where(c => c.CategoryId == categoryId)
                .Select(c => c.Event)
                .FirstOrDefaultAsync();

            if (eventItem == null)
                return ServiceResult.NotFound("Category not found.");

            // Priority order matters: status gates come first so a Draft/Cancelled
            // event doesn't accidentally surface a date-window error and mislead
            // the client about why registration is closed.
            if (eventItem.Status == EventStatus.Draft)
                return ServiceResult.Conflict("EventNotPublished", "This event has not been published yet.");

            if (eventItem.Status == EventStatus.Cancelled || eventItem.Status == EventStatus.Completed)
                return ServiceResult.Conflict("EventEnded", "This event is no longer accepting registrations.");

            var now = DateTime.UtcNow;
            if (now < eventItem.RegistrationStartDate)
                return ServiceResult.Conflict("RegistrationNotStarted", "Registration for this event has not started yet.");

            if (now > eventItem.RegistrationEndDate)
                return ServiceResult.Conflict("RegistrationClosed", "Registration for this event has closed.");

            return null;
        }

        /// <summary>
        /// Closes every open invitation and join request of someone who is joining a team, in
        /// the whole event: accepted for that team, rejected for the others. One left open
        /// would bring them back after they were removed. For every way into a team, inside
        /// its transaction and with <see cref="EventLock.People"/> held; the caller saves.
        /// </summary>
        public static async Task SettleInvitationsAsync(ApplicationDbContext db, Guid userId, Guid teamId, Guid eventId)
        {
            var open = await db.TeamInvitations
                .Where(ti => ti.JoiningUserId == userId &&
                             ti.Status == InvitationStatus.Pending &&
                             ti.Team.Category.EventId == eventId)
                .ToListAsync();
            foreach (var invitation in open)
            {
                invitation.Status = invitation.TeamId == teamId ? InvitationStatus.Accepted : InvitationStatus.Rejected;
                invitation.RespondedAt = DateTime.UtcNow;
            }
        }
    }
}
