using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Team;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    /// <summary>Removing a member of an approved team, which a judge has to allow.</summary>
    public class KickRequestService(
        ApplicationDbContext context,
        INotificationService notificationService,
        ILogger<KickRequestService> logger)
        : TeamChangingService(context, notificationService, logger), IKickRequestService
    {
        public async Task<ServiceResult> CreateKickRequestAsync(
            Guid currentUserId, Guid teamId, Guid userId, CreateKickRequestRequest request)
        {
            var judges = new List<Guid>();
            var teamName = "";

            var result = await ChangeTeamAsync(teamId, async team =>
            {
                if (team.LeaderId != currentUserId)
                    return ServiceResult.Forbidden();

                if (team.Status != TeamStatus.Approved)
                    return ServiceResult.BadRequest("Only approved teams can submit kick requests.");

                if (!team.Members.Any(m => m.UserId == userId))
                    return ServiceResult.NotFound("Member not found in this team.");

                if (userId == currentUserId)
                    return ServiceResult.BadRequest("You cannot kick yourself.");

                var tooSmall = RefuseIfTooSmallWithoutOne(team);
                if (tooSmall != null)
                    return tooSmall;

                if (await _context.KickRequests.AnyAsync(kr =>
                        kr.TeamId == teamId && kr.UserId == userId && kr.Status == "Pending"))
                    return ServiceResult.BadRequest("A kick request for this member is already pending.");

                _context.KickRequests.Add(new KickRequest { TeamId = teamId, UserId = userId, Reason = request.Reason.Trim() });
                await _context.SaveChangesAsync();

                judges = await _context.JudgeAssignments
                    .Where(ja => ja.CategoryId == team.CategoryId && ja.RoundId == team.CurrentRoundId)
                    .Select(ja => ja.JudgeId)
                    .Distinct()
                    .ToListAsync();
                teamName = team.TeamName;
                return ServiceResult.OkMessage("Kick request submitted for Judge approval.");
            });

            if (result.Outcome == ServiceOutcome.Ok && judges.Count > 0)
                await NotifyAsync(
                    judges, "Member Kick Request",
                    $"Leader of team {teamName} requested to kick a member. Reason: {request.Reason}");

            return result;
        }

        public async Task<ServiceResult> GetPendingKickRequestsForJudgeAsync(Guid judgeUserId)
        {
            var assignedPairs = await _context.JudgeAssignments
                .Where(ja => ja.JudgeId == judgeUserId)
                .Select(ja => new { ja.CategoryId, ja.RoundId, ja.TeamId })
                .ToListAsync();

            var pendingRequests = await _context.KickRequests
                .Include(kr => kr.Team)
                .Include(kr => kr.User)
                .Where(kr => kr.Status == "Pending")
                .ToListAsync();

            var judgeRequests = pendingRequests
                .Where(kr => assignedPairs.Any(ja => ja.CategoryId == kr.Team.CategoryId && ja.RoundId == kr.Team.CurrentRoundId && (ja.TeamId == null || ja.TeamId == kr.TeamId)))
                .Select(kr => new
                {
                    kr.KickRequestId,
                    kr.TeamId,
                    teamName = kr.Team.TeamName,
                    userId = kr.UserId,
                    userName = kr.User.FullName,
                    userEmail = kr.User.Email,
                    kr.Reason,
                    kr.Status,
                    kr.RequestedAt
                })
                .OrderByDescending(kr => kr.RequestedAt)
                .ToList();

            return ServiceResult.Ok(judgeRequests);
        }

        public async Task<ServiceResult> ApproveKickRequestAsync(Guid judgeUserId, Guid kickRequestId)
        {
            var (result, kickRequest) = await ResolveKickRequestAsync(judgeUserId, kickRequestId, TryApproveKickRequestAsync);
            if (result.Outcome != ServiceOutcome.Ok)
                return result;

            await NotifyAsync(
                [kickRequest.UserId],
                "Removed from team",
                $"You were removed from team {kickRequest.Team.TeamName} after Judge approval.");
            await NotifyAsync(
                [kickRequest.Team.LeaderId],
                "Kick Request Approved",
                $"Your request to kick member {kickRequest.User.FullName} was approved by the Judge.");
            return result;
        }

        private async Task<ServiceResult> TryApproveKickRequestAsync(KickRequest kickRequest)
        {
            var team = kickRequest.Team;
            var over = EventRules.RefuseIfOver(team.Category.Event.Status);
            if (over != null)
                return over;

            // It may have been eliminated or rejected since the leader asked.
            if (team.Status != TeamStatus.Approved)
                return ServiceResult.Conflict(
                    "TeamNotApproved", "This team is no longer approved, so nobody can be removed from it this way.");

            // The team may have been through another approval since, with other members or leader.
            var membership = team.Members.FirstOrDefault(m => m.UserId == kickRequest.UserId);
            if (membership == null)
                return ServiceResult.Conflict("MemberHasLeft", "This person is no longer in the team. Reject the request to close it.");
            if (team.LeaderId == kickRequest.UserId)
                return ServiceResult.Conflict(
                    "MemberLeadsTeam", "This person now leads the team, so they cannot be removed. Reject the request to close it.");

            var tooSmall = RefuseIfTooSmallWithoutOne(team);
            if (tooSmall != null)
                return tooSmall;

            _context.TeamMembers.Remove(membership);
            kickRequest.Status = "Approved";
            await _context.SaveChangesAsync();

            return ServiceResult.OkMessage("Kick request approved. Member has been removed from the team.");
        }

        /// <summary>Changes no team, so a request left open can be cleared at any time.</summary>
        public async Task<ServiceResult> RejectKickRequestAsync(Guid judgeUserId, Guid kickRequestId)
        {
            var (result, kickRequest) = await ResolveKickRequestAsync(judgeUserId, kickRequestId, async request =>
            {
                request.Status = "Rejected";
                await _context.SaveChangesAsync();
                return ServiceResult.OkMessage("Kick request rejected. Member remains in the team.");
            });

            if (result.Outcome == ServiceOutcome.Ok)
                await NotifyAsync(
                    [kickRequest.Team.LeaderId],
                    "Kick Request Rejected",
                    $"Your request to kick member {kickRequest.User.FullName} was rejected by the Judge.");

            return result;
        }

        /// <summary>
        /// Loads a pending request while nobody else can answer it or change its team, then
        /// applies the answer. Returns the request too, to tell people about it.
        /// </summary>
        private async Task<(ServiceResult Result, KickRequest Request)> ResolveKickRequestAsync(
            Guid judgeUserId, Guid kickRequestId, Func<KickRequest, Task<ServiceResult>> resolve)
        {
            var teamId = await _context.KickRequests
                .Where(kr => kr.KickRequestId == kickRequestId)
                .Select(kr => kr.TeamId)
                .FirstOrDefaultAsync();

            KickRequest? kickRequest = null;
            var result = await LockedTransaction.RunAsync(_context, _logger, EventLock.ToChangeTeam(teamId), async () =>
            {
                kickRequest = await _context.KickRequests
                    .Include(kr => kr.User)
                    .Include(kr => kr.Team)
                        .ThenInclude(t => t.Members)
                    .Include(kr => kr.Team)
                        .ThenInclude(t => t.Category)
                            .ThenInclude(c => c.Event)
                    .FirstOrDefaultAsync(kr => kr.KickRequestId == kickRequestId);
                if (kickRequest == null)
                    return ServiceResult.NotFound("Kick request not found.");

                if (!await MayResolveAsync(judgeUserId, kickRequest.Team))
                    return ServiceResult.Forbidden();

                return kickRequest.Status == "Pending"
                    ? await resolve(kickRequest)
                    : ServiceResult.BadRequest("Kick request has already been resolved.");
            });
            return (result, kickRequest!);
        }

        /// <summary>A judge of the team's current round, or an administrator.</summary>
        private async Task<bool> MayResolveAsync(Guid userId, Team team) =>
            await _context.JudgeAssignments.AnyAsync(ja =>
                ja.JudgeId == userId && ja.CategoryId == team.CategoryId && ja.RoundId == team.CurrentRoundId &&
                (ja.TeamId == null || ja.TeamId == team.TeamId)) ||
            await _context.UserRoles.AnyAsync(ur =>
                ur.UserId == userId && _context.Roles.Any(r => r.Id == ur.RoleId && r.Name == "Admin"));

        /// <summary>An approved team has to keep enough members, or it could no longer have been approved.</summary>
        private static ServiceResult? RefuseIfTooSmallWithoutOne(Team team) =>
            team.Members.Count > EventRules.MinTeamSize
                ? null
                : ServiceResult.Conflict(
                    "TeamTooSmall", $"An approved team needs at least {EventRules.MinTeamSize} members, so nobody can be removed from it.");
    }
}
