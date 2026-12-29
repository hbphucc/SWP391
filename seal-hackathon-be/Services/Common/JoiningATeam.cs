using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.Models.Enums;

namespace SEAL.NET.Services.Common
{
    public static class JoiningATeam
    {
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
