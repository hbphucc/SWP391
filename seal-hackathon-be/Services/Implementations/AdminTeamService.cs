using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Team;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class AdminTeamService : IAdminTeamService
    {
        private readonly ApplicationDbContext _context;
        private readonly INotificationService _notificationService;
        private readonly IAuditLogService _auditLogService;
        private readonly ILogger<AdminTeamService> _logger;

        public AdminTeamService(
            ApplicationDbContext context,
            INotificationService notificationService,
            IAuditLogService auditLogService,
            ILogger<AdminTeamService> logger)
        {
            _context = context;
            _notificationService = notificationService;
            _auditLogService = auditLogService;
            _logger = logger;
        }

        public async Task<ServiceResult> GetTeamsAsync(Guid? eventId, TeamStatus? status)
        {
            var teams = await _context.Teams
                .Where(t => (eventId == null || t.Category.EventId == eventId) &&
                            (status == null || t.Status == status))
                .OrderByDescending(t => t.CreatedAt)
                .Select(t => new
                {
                    t.TeamId,
                    t.TeamName,
                    status = t.Status.ToString(),
                    t.EliminationReason,
                    t.EliminatedAt,
                    t.FinalRank,
                    t.FinalPrize,
                    category = new
                    {
                        t.Category!.CategoryId,
                        t.Category.CategoryName,
                        t.Category.EventId
                    },
                    currentRound = t.CurrentRound == null ? null : new
                    {
                        t.CurrentRound.RoundId,
                        t.CurrentRound.RoundName
                    },
                    members = t.Members.Select(m => new
                    {
                        m.UserId,
                        m.User!.FullName,
                        m.User.Email
                    })
                })
                .ToListAsync();

            return ServiceResult.Ok(teams);
        }

        /// <summary>
        /// Loads the team while nobody else can change it or close its round, applies the
        /// change with its audit entry, and tells the members once it is saved.
        /// </summary>
        private async Task<ServiceResult> ChangeTeamAsync(
            Guid teamId,
            Func<Team, Task<ServiceResult>> change,
            Func<Team, (string Title, string Message)> notice)
        {
            Team? team = null;
            var result = await LockedTransaction.RunAsync(_context, _logger, EventLock.ToChangeTeam(teamId), async () =>
            {
                team = await _context.Teams
                    .Include(t => t.Members)
                    .Include(t => t.CurrentRound)
                    .Include(t => t.Category)
                        .ThenInclude(c => c.Event)
                    .FirstOrDefaultAsync(t => t.TeamId == teamId);
                return team == null ? ServiceResult.NotFound("Team not found.") : await change(team);
            });

            if (result.Outcome == ServiceOutcome.Ok)
            {
                var (title, message) = notice(team!);
                await AfterCommit.NotifyAsync(_context, _logger, () => _notificationService.CreateForUsersAsync(
                    team!.Members.Select(m => m.UserId), title, message, "team"));
            }

            return result;
        }

        public Task<ServiceResult> ApproveTeamAsync(Guid? actorUserId, Guid teamId) => ChangeTeamAsync(
            teamId,
            team => TryApproveTeamAsync(actorUserId, team),
            team => ("Team approved", $"Team {team.TeamName} has been approved."));

        private async Task<ServiceResult> TryApproveTeamAsync(Guid? actorUserId, Team team)
        {
            // Approving a champion or an eliminated team would undo its result.
            if (team.Status != TeamStatus.Pending)
                return ServiceResult.BadRequest("Only a team that is waiting for approval can be approved.");

            if (team.CurrentRound?.IsCompleted == true)
                return ServiceResult.BadRequest(
                    $"{team.CurrentRound.RoundName} has already closed, so this team can no longer take part.");

            var over = EventRules.RefuseIfOver(team.Category.Event.Status);
            if (over != null)
                return over;

            if (team.Members.Count is < EventRules.MinTeamSize or > EventRules.MaxTeamSize)
                return ServiceResult.BadRequest("Team must have 3 to 5 members before approval.");

            team.Status = TeamStatus.Approved;

            await _context.SaveChangesAsync();
            await _auditLogService.LogAsync(
                actorUserId,
                "approve_team",
                "Team",
                team.TeamId.ToString(),
                $"Approved team {team.TeamName}.");

            return ServiceResult.OkMessage("Team approved successfully.");
        }

        public Task<ServiceResult> RejectTeamAsync(Guid? actorUserId, Guid teamId) => ChangeTeamAsync(
            teamId,
            team => TryRejectTeamAsync(actorUserId, team),
            team => ("Team rejected", $"Team {team.TeamName} was rejected."));

        private async Task<ServiceResult> TryRejectTeamAsync(Guid? actorUserId, Team team)
        {
            var over = EventRules.RefuseIfOver(team.Category.Event.Status);
            if (over != null)
                return over;

            if (team.Status != TeamStatus.Pending && !EventRules.Competing.Contains(team.Status))
                return ServiceResult.BadRequest("This team is no longer taking part.");

            team.Status = TeamStatus.Rejected;

            await _context.SaveChangesAsync();
            await _auditLogService.LogAsync(
                actorUserId,
                "reject_team",
                "Team",
                team.TeamId.ToString(),
                $"Rejected team {team.TeamName}.");

            return ServiceResult.OkMessage("Team rejected successfully.");
        }

        public Task<ServiceResult> EliminateTeamAsync(Guid? actorUserId, Guid teamId, EliminateTeamRequest request) => ChangeTeamAsync(
            teamId,
            team => TryEliminateTeamAsync(actorUserId, team, request),
            team => ("Team eliminated", $"Team {team.TeamName} was eliminated. Reason: {request.Reason}"));

        private async Task<ServiceResult> TryEliminateTeamAsync(Guid? actorUserId, Team team, EliminateTeamRequest request)
        {
            // Its rank and prize would stay behind, and the teams below it would not move up.
            var over = EventRules.RefuseIfOver(team.Category.Event.Status);
            if (over != null)
                return over;

            if (team.Status == TeamStatus.Eliminated)
                return ServiceResult.BadRequest("Team is already eliminated.");

            if (!EventRules.Competing.Contains(team.Status))
                return ServiceResult.BadRequest("Only an approved team that is still in the competition can be eliminated.");

            team.Status = TeamStatus.Eliminated;
            team.EliminationReason = request.Reason;
            team.EliminatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            await _auditLogService.LogAsync(
                actorUserId,
                "eliminate_team",
                "Team",
                team.TeamId.ToString(),
                $"Eliminated team {team.TeamName}. Reason: {request.Reason}");

            return ServiceResult.Ok(new
            {
                message = "Team eliminated successfully.",
                team = new
                {
                    team.TeamId,
                    team.TeamName,
                    status = team.Status.ToString(),
                    team.EliminationReason,
                    team.EliminatedAt,
                    category = team.Category == null ? null : new
                    {
                        team.Category.CategoryId,
                        team.Category.CategoryName
                    },
                    currentRound = team.CurrentRound == null ? null : new
                    {
                        team.CurrentRound.RoundId,
                        team.CurrentRound.RoundName
                    }
                }
            });
        }
    }
}
