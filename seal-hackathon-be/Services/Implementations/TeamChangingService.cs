using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    /// <summary>
    /// What every service that changes a team shares: one change at a time, by the right
    /// person, while the team can still change.
    /// </summary>
    public abstract class TeamChangingService(
        ApplicationDbContext context, INotificationService notificationService, ILogger logger)
    {
        protected readonly ApplicationDbContext _context = context;
        protected readonly ILogger _logger = logger;

        /// <summary>
        /// Loads the team while nobody else can change it or its event, then applies the
        /// change. Refuses once the event is over, so that its teams stay as they competed.
        /// </summary>
        protected Task<ServiceResult> ChangeTeamAsync(Guid teamId, Func<Team, Task<ServiceResult>> change) =>
            LockedTransaction.RunAsync(_context, _logger, EventLock.ToChangeTeam(teamId), async () =>
            {
                var team = await _context.Teams
                    .Include(t => t.Members)
                    .Include(t => t.Category)
                        .ThenInclude(c => c.Event)
                    .FirstOrDefaultAsync(t => t.TeamId == teamId);
                if (team == null)
                    return ServiceResult.NotFound("Team not found.");

                return EventRules.RefuseIfOver(team.Category.Event.Status) ?? await change(team);
            });

        /// <summary>Same, for changes that only the leader can make, and only before the team is approved.</summary>
        protected Task<ServiceResult> ChangePendingTeamAsync(
            Guid currentUserId, Guid teamId, Func<Team, Task<ServiceResult>> change) =>
            ChangeTeamAsync(teamId, async team =>
            {
                if (team.LeaderId != currentUserId)
                    return ServiceResult.Forbidden();

                return team.Status == TeamStatus.Pending
                    ? await change(team)
                    : ServiceResult.BadRequest("Only a team that is waiting for approval can be changed.");
            });

        protected Task NotifyAsync(IEnumerable<Guid> userIds, string title, string message) =>
            AfterCommit.NotifyAsync(
                _context, _logger, () => notificationService.CreateForUsersAsync(userIds, title, message, "team"));
    }
}
