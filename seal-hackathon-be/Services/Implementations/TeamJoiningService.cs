using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Team;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    /// <summary>The ways into a team: an invitation, a request to join, or being added by its leader.</summary>
    public class TeamJoiningService(
        ApplicationDbContext context,
        INotificationService notificationService,
        UserManager<ApplicationUser> userManager,
        ILogger<TeamJoiningService> logger)
        : TeamChangingService(context, notificationService, logger), ITeamJoiningService
    {
        /// <summary>
        /// Both ways to invite come here, so neither can be used to get around a rule: by
        /// student code or email from the team page, and by picking someone in matchmaking.
        /// </summary>
        public async Task<ServiceResult> InviteMemberAsync(Guid currentUserId, CreateInvitationRequest request)
        {
            var (inviteeId, teamName) = (Guid.Empty, "");

            var result = await ChangePendingTeamAsync(currentUserId, request.TeamId, async team =>
            {
                var registrationClosed = await JoiningATeam.RefuseUnlessRegistrationOpenAsync(_context, team.CategoryId);
                if (registrationClosed != null)
                    return registrationClosed;

                var (user, refusal) = request.InviteeUserId is { } id && id != Guid.Empty
                    ? (await _context.Users.FirstOrDefaultAsync(u => u.Id == id), null)
                    : string.IsNullOrWhiteSpace(request.StudentCodeOrEmail)
                        ? (null, null)
                        : await PersonLookup.FindAsync(_context, request.StudentCodeOrEmail);
                if (refusal != null)
                    return refusal;

                if (user == null)
                    return ServiceResult.NotFound("No active user found for that student code or email.");

                await _context.Database.ExecuteSqlAsync(EventLock.People(user.Id));
                refusal = await RefuseNewMemberAsync(team, user);
                if (refusal != null)
                    return refusal;

                var pending = await FindPendingAsync(team.TeamId, user.Id);
                if (pending != null)
                    return ServiceResult.BadRequest(pending.IsJoinRequest
                        ? "This person has already asked to join your team. Accept their request instead."
                        : "You have already sent a pending invitation to this user.");

                _context.TeamInvitations.Add(new TeamInvitation
                {
                    TeamId = team.TeamId,
                    InviterUserId = currentUserId,
                    InviteeUserId = user.Id,
                    JoiningUserId = user.Id,
                    Status = InvitationStatus.Pending,
                    Message = string.IsNullOrWhiteSpace(request.Message)
                        ? $"Invitation to join team {team.TeamName}"
                        : request.Message.Trim(),
                    CreatedAt = DateTime.UtcNow
                });
                await _context.SaveChangesAsync();

                (inviteeId, teamName) = (user.Id, team.TeamName);
                return ServiceResult.OkMessage("Invitation sent successfully.");
            });

            if (result.Outcome == ServiceOutcome.Ok)
                await NotifyAsync([inviteeId], "Team Invitation", $"You have been invited to join team {teamName}.");

            return result;
        }

        public async Task<ServiceResult> RequestToJoinTeamAsync(Guid currentUserId, Guid teamId)
        {
            var (leaderId, teamName) = (Guid.Empty, "");

            var result = await ChangeTeamAsync(teamId, async team =>
            {
                var registrationClosed = await JoiningATeam.RefuseUnlessRegistrationOpenAsync(_context, team.CategoryId);
                if (registrationClosed != null)
                    return registrationClosed;

                if (team.Status != TeamStatus.Pending)
                    return ServiceResult.BadRequest("This team is already approved and closed to changes.");

                if (team.Members.Count >= EventRules.MaxTeamSize)
                    return ServiceResult.BadRequest("This team is already full.");

                if (team.Members.Any(m => m.UserId == currentUserId))
                    return ServiceResult.BadRequest("You are already a member of this team.");

                await _context.Database.ExecuteSqlAsync(EventLock.People(currentUserId));
                var pending = await FindPendingAsync(teamId, currentUserId);
                if (pending != null)
                    return ServiceResult.BadRequest(pending.IsJoinRequest
                        ? "You have already sent a pending join request to this team."
                        : "This team has already invited you. Accept its invitation instead.");

                if (await _context.TeamMembers.AnyAsync(tm =>
                        tm.UserId == currentUserId && tm.Team!.Category.EventId == team.Category.EventId))
                    return ServiceResult.BadRequest("You have already joined another team in this event.");

                _context.TeamInvitations.Add(new TeamInvitation
                {
                    TeamId = teamId,
                    InviterUserId = currentUserId,
                    InviteeUserId = team.LeaderId,
                    JoiningUserId = currentUserId,
                    Message = "Request to join your team."
                });
                await _context.SaveChangesAsync();

                (leaderId, teamName) = (team.LeaderId, team.TeamName);
                return ServiceResult.OkMessage("Join request sent successfully.");
            });

            if (result.Outcome == ServiceOutcome.Ok)
            {
                var applicant = await _context.Users
                    .Where(u => u.Id == currentUserId).Select(u => u.FullName).FirstOrDefaultAsync();
                await NotifyAsync([leaderId], "Join Request", $"{applicant} has requested to join your team {teamName}.");
            }

            return result;
        }

        public async Task<ServiceResult> AddMemberAsync(Guid currentUserId, Guid teamId, AddTeamMemberRequest request)
        {
            var teamName = "";

            var result = await ChangePendingTeamAsync(currentUserId, teamId, async team =>
            {
                var registrationClosed = await JoiningATeam.RefuseUnlessRegistrationOpenAsync(_context, team.CategoryId);
                if (registrationClosed != null)
                    return registrationClosed;

                await _context.Database.ExecuteSqlAsync(EventLock.People(request.UserId));
                var user = await userManager.FindByIdAsync(request.UserId.ToString());
                if (user == null)
                    return ServiceResult.NotFound("User not found.");

                var refusal = await RefuseNewMemberAsync(team, user);
                if (refusal != null)
                    return refusal;

                _context.TeamMembers.Add(new TeamMember { TeamId = team.TeamId, UserId = user.Id, Role = "Member" });
                await JoiningATeam.SettleInvitationsAsync(_context, user.Id, team.TeamId, team.Category.EventId);
                await _context.SaveChangesAsync();

                teamName = team.TeamName;
                return ServiceResult.OkMessage("Member added successfully.");
            });

            if (result.Outcome == ServiceOutcome.Ok)
                await NotifyAsync([request.UserId], "Added to team", $"You were added to team {teamName}.");

            return result;
        }

        /// <summary>
        /// Why this person cannot join the team, or <c>null</c> when they can. The caller has
        /// checked that the leader is asking and that the team is waiting for approval.
        /// </summary>
        private async Task<ServiceResult?> RefuseNewMemberAsync(Team team, ApplicationUser user)
        {
            if (team.Members.Count >= EventRules.MaxTeamSize)
                return ServiceResult.BadRequest($"A team can have maximum {EventRules.MaxTeamSize} members.");

            if (user.Id == team.LeaderId)
                return ServiceResult.BadRequest("You cannot add yourself to your own team.");

            if (!user.IsApproved)
                return ServiceResult.BadRequest("This user's account is disabled or not allowed to access.");

            var alreadyInTeam = team.Members.Any(m => m.UserId == user.Id);
            if (alreadyInTeam)
                return ServiceResult.BadRequest("User is already in this team.");

            var eventId = team.Category!.EventId;

            var categoryIdsInSameEvent = await _context.Categories
                .Where(c => c.EventId == eventId)
                .Select(c => c.CategoryId)
                .ToListAsync();

            var alreadyJoinedEvent = await _context.TeamMembers
                .Include(tm => tm.Team)
                .AnyAsync(tm =>
                    tm.UserId == user.Id &&
                    categoryIdsInSameEvent.Contains(tm.Team!.CategoryId));

            if (alreadyJoinedEvent)
                return ServiceResult.BadRequest("User already joined another team in this event.");

            return null;
        }

        /// <summary>The open invitation or join request that would bring this person into the team.</summary>
        private Task<TeamInvitation?> FindPendingAsync(Guid teamId, Guid joiningUserId) =>
            _context.TeamInvitations.FirstOrDefaultAsync(ti =>
                ti.TeamId == teamId && ti.JoiningUserId == joiningUserId && ti.Status == InvitationStatus.Pending);
    }
}
