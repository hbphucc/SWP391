using System.Linq.Expressions;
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
    /// <summary>Registers teams, and lets the people in them change or leave them.</summary>
    public class TeamService(
        ApplicationDbContext context,
        INotificationService notificationService,
        UserManager<ApplicationUser> userManager,
        ILogger<TeamService> logger)
        : TeamChangingService(context, notificationService, logger), ITeamService
    {
        public async Task<ServiceResult> CreateTeamAsync(Guid leaderId, CreateTeamRequest request)
        {
            Team? team = null;
            List<Guid> invitedMemberIds = [];

            var result = await LockedTransaction.RunAsync(
                _context, _logger, EventLock.ToCreateTeam(request.CategoryId), async () =>
                {
                    (var refusal, team, invitedMemberIds) = await TryCreateTeamAsync(leaderId, request);
                    if (refusal != null)
                        return refusal;

                    await _context.SaveChangesAsync();
                    return ServiceResult.Ok(new
                    {
                        message = "Team registered successfully and invitations have been sent.",
                        teamId = team!.TeamId,
                        teamName = team.TeamName,
                        status = team.Status.ToString()
                    });
                });

            if (result.Outcome != ServiceOutcome.Ok)
                return result;

            if (invitedMemberIds.Count > 0)
                await NotifyAsync(invitedMemberIds, "Team Invitation", $"You have been invited to join team {team!.TeamName}.");

            if (request.MentorId.HasValue)
                await NotifyAsync(
                    [request.MentorId.Value],
                    "Mentor Invitation",
                    $"Team {team!.TeamName} invited you to be their mentor. Accept or decline from your dashboard.");

            return result;
        }

        /// <summary>Checks the rules and stages the new team. The caller saves and commits.</summary>
        private async Task<(ServiceResult? Error, Team? Team, List<Guid> InvitedMemberIds)> TryCreateTeamAsync(
            Guid leaderId, CreateTeamRequest request)
        {
            var leader = await userManager.FindByIdAsync(leaderId.ToString());
            if (leader == null)
                return (ServiceResult.NotFound("User not found."), null, []);

            if (!leader.IsApproved)
                return (ServiceResult.BadRequest("Your account is disabled or not allowed to access."), null, []);

            var category = await _context.Categories
                .Include(c => c.Event)
                .FirstOrDefaultAsync(c => c.CategoryId == request.CategoryId);

            if (category == null)
                return (ServiceResult.NotFound("Category not found."), null, []);

            var registrationValidation = await JoiningATeam.RefuseUnlessRegistrationOpenAsync(_context, request.CategoryId);
            if (registrationValidation != null)
                return (registrationValidation, null, []);

            var eventId = category.EventId;

            (var refusal, var allMemberIds) = await FindMembersAsync(leaderId, request);
            if (refusal != null)
                return (refusal, null, []);

            await _context.Database.ExecuteSqlAsync(EventLock.People([.. allMemberIds]));

            refusal = await RefuseMembersAsync(allMemberIds, eventId);
            if (refusal != null)
                return (refusal, null, []);

            var teamName = request.TeamName.Trim();
            if (await IsNameTakenAsync(request.CategoryId, teamName))
                return (ServiceResult.BadRequest("Team name already exists in this category."), null, []);

            // Before anything is added: a notice sent later saves whatever is tracked by then.
            refusal = request.MentorId is { } mentorId ? await RefuseMentorAsync(mentorId, eventId) : null;
            if (refusal != null)
                return (refusal, null, []);

            // A practice round that has ended is skipped: its teams have moved on.
            var firstRound = await _context.Rounds
                .Where(r => r.EventId == eventId && !(r.IsCalibration && r.IsCompleted))
                .OrderBy(r => r.RoundOrder)
                .FirstOrDefaultAsync();

            var team = new Team
            {
                TeamName = teamName,
                LeaderId = leaderId,
                CategoryId = request.CategoryId,
                CurrentRoundId = firstRound?.RoundId,
                Status = TeamStatus.Pending
            };

            _context.Teams.Add(team);

            // Add leader as the sole initial member of the team
            _context.TeamMembers.Add(new TeamMember
            {
                TeamId = team.TeamId,
                UserId = leaderId,
                Role = "Leader"
            });

            await JoiningATeam.SettleInvitationsAsync(_context, leaderId, team.TeamId, eventId);

            // For all other members, stage a pending team invitation. Notifications are
            // sent after the save below, never between Add() calls — notifying here
            // would flush a partially built team through the shared DbContext.
            var invitedMemberIds = allMemberIds.Where(id => id != leaderId).ToList();
            foreach (var memberId in invitedMemberIds)
            {
                _context.TeamInvitations.Add(new TeamInvitation
                {
                    TeamId = team.TeamId,
                    InviterUserId = leaderId,
                    InviteeUserId = memberId,
                    JoiningUserId = memberId,
                    Status = InvitationStatus.Pending,
                    Message = $"Invitation to join team {team.TeamName}",
                    CreatedAt = DateTime.UtcNow
                });
            }

            // Mentor assignments are now handled directly by Admin.
            return (null, team, invitedMemberIds);
        }

        /// <summary>Everybody the leader named, by id or by student code or email, and the leader.</summary>
        private async Task<(ServiceResult? Refusal, List<Guid> MemberIds)> FindMembersAsync(Guid leaderId, CreateTeamRequest request)
        {
            var memberIdsFromCodes = new List<Guid>();
            var memberCodes = request.MemberStudentCodesOrEmails
                .Concat(request.MemberStudentCodes)
                .Where(code => !string.IsNullOrWhiteSpace(code))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var memberCode in memberCodes)
            {
                var (member, refusal) = await PersonLookup.FindAsync(_context, memberCode);
                if (refusal != null)
                    return (refusal, []);

                if (member == null)
                    return (ServiceResult.BadRequest($"No active user found for student code or email: {memberCode}."), []);

                memberIdsFromCodes.Add(member.Id);
            }

            var allMemberIds = request.MemberIds
                .Concat(memberIdsFromCodes)
                .Append(leaderId)
                .Distinct()
                .ToList();

            if (allMemberIds.Count is < EventRules.MinTeamSize or > EventRules.MaxTeamSize)
                return (ServiceResult.BadRequest(
                    $"A team must have {EventRules.MinTeamSize} to {EventRules.MaxTeamSize} members including the leader."), []);

            return (null, allMemberIds);
        }

        /// <summary>Why these people cannot form a team, or <c>null</c> when they can. The caller holds them.</summary>
        private async Task<ServiceResult?> RefuseMembersAsync(List<Guid> allMemberIds, Guid eventId)
        {
            var existingUsers = await _context.Users
                .Where(u => allMemberIds.Contains(u.Id))
                .Select(u => u.Id)
                .ToListAsync();

            if (existingUsers.Count != allMemberIds.Count)
                return ServiceResult.BadRequest("One or more members do not exist.");

            var unapprovedUsers = await _context.Users
                .Where(u => allMemberIds.Contains(u.Id) && !u.IsApproved)
                .Select(u => u.FullName)
                .ToListAsync();

            if (unapprovedUsers.Any())
                return ServiceResult.BadRequest(
                    "One or more members' accounts are disabled or not allowed to access.",
                    new { users = unapprovedUsers });

            var categoryIdsInSameEvent = await _context.Categories
                .Where(c => c.EventId == eventId)
                .Select(c => c.CategoryId)
                .ToListAsync();

            var alreadyJoined = await _context.TeamMembers
                .Include(tm => tm.Team)
                .Where(tm =>
                    allMemberIds.Contains(tm.UserId) &&
                    categoryIdsInSameEvent.Contains(tm.Team!.CategoryId))
                .Select(tm => new
                {
                    tm.UserId,
                    tm.User!.FullName,
                    tm.Team!.TeamName
                })
                .ToListAsync();

            if (alreadyJoined.Any())
                return ServiceResult.BadRequest(
                    "One or more members already joined a team in this event.",
                    new { users = alreadyJoined });

            return null;
        }

        private async Task<ServiceResult?> RefuseMentorAsync(Guid mentorId, Guid eventId)
        {
            var mentor = await userManager.FindByIdAsync(mentorId.ToString());
            if (mentor == null)
                return ServiceResult.BadRequest("Selected mentor was not found.");

            if (!mentor.IsApproved)
                return ServiceResult.BadRequest("Selected mentor's account is disabled.");

            if (!await userManager.IsInRoleAsync(mentor, "Mentor"))
                return ServiceResult.BadRequest("Selected user is not a mentor.");

            var mentorIsRegistered = await _context.Events
                .Where(e => e.EventId == eventId)
                .SelectMany(e => e.RegisteredMentors)
                .AnyAsync(u => u.Id == mentor.Id);
            if (!mentorIsRegistered)
                return ServiceResult.BadRequest("Selected mentor has not registered for this event.");

            return null;
        }

        /// <summary>Takes a trimmed name, and only counts while the track is held, see <see cref="EventLock.Track"/>.</summary>
        private Task<bool> IsNameTakenAsync(Guid categoryId, string name, Guid? exceptTeamId = null) =>
            _context.Teams.AnyAsync(t =>
                t.TeamId != exceptTeamId &&
                t.CategoryId == categoryId &&
                t.TeamName.Trim().ToLower() == name.ToLower());

        public Task<ServiceResult> UpdateTeamAsync(Guid currentUserId, Guid teamId, UpdateTeamRequest request) =>
            ChangePendingTeamAsync(currentUserId, teamId, async team =>
            {
                await _context.Database.ExecuteSqlAsync(EventLock.Track(team.CategoryId));

                var teamName = request.TeamName.Trim();
                if (await IsNameTakenAsync(team.CategoryId, teamName, team.TeamId))
                    return ServiceResult.BadRequest("Team name already exists in this category.");

                team.TeamName = teamName;
                await _context.SaveChangesAsync();

                return ServiceResult.OkMessage("Team updated successfully.");
            });

        public async Task<ServiceResult> TransferLeaderAsync(Guid currentUserId, Guid teamId, TransferLeaderRequest request)
        {
            var (newLeaderId, teamName) = (Guid.Empty, "");

            var result = await ChangePendingTeamAsync(currentUserId, teamId, async team =>
            {
                var (newLeader, refusal) = await PersonLookup.FindAsync(_context, request.NewLeaderStudentCodeOrEmail);
                if (refusal != null)
                    return refusal;

                if (newLeader == null)
                    return ServiceResult.NotFound("No team member found for that student code or email.");

                var newLeaderMembership = team.Members.FirstOrDefault(m => m.UserId == newLeader.Id);
                if (newLeaderMembership == null)
                    return ServiceResult.BadRequest("New leader must be an existing team member.");

                var currentLeaderMembership = team.Members.FirstOrDefault(m => m.UserId == currentUserId);
                if (currentLeaderMembership != null)
                    currentLeaderMembership.Role = "Member";

                newLeaderMembership.Role = "Leader";
                team.LeaderId = newLeader.Id;
                await _context.SaveChangesAsync();

                (newLeaderId, teamName) = (newLeader.Id, team.TeamName);
                return ServiceResult.OkMessage("Team leader transferred successfully.");
            });

            if (result.Outcome == ServiceOutcome.Ok)
                await NotifyAsync([newLeaderId], "Team leadership transferred", $"You are now the leader of team {teamName}.");

            return result;
        }

        public async Task<ServiceResult> RemoveMemberAsync(Guid currentUserId, Guid teamId, Guid userId)
        {
            var teamName = "";

            var result = await ChangePendingTeamAsync(currentUserId, teamId, async team =>
            {
                if (team.LeaderId == userId)
                    return ServiceResult.BadRequest("Leader cannot be removed from the team.");

                var member = team.Members.FirstOrDefault(m => m.UserId == userId);
                if (member == null)
                    return ServiceResult.NotFound("Member not found in this team.");

                _context.TeamMembers.Remove(member);
                await _context.SaveChangesAsync();

                teamName = team.TeamName;
                return ServiceResult.OkMessage("Member removed successfully.");
            });

            if (result.Outcome == ServiceOutcome.Ok)
                await NotifyAsync([userId], "Removed from team", $"You were removed from team {teamName}.");

            return result;
        }

        public async Task<ServiceResult> LeaveTeamAsync(Guid currentUserId, Guid teamId)
        {
            var tellOthers = new List<Guid>();
            var (title, message) = ("", "");

            var result = await ChangeTeamAsync(teamId, async team =>
            {
                var membership = team.Members.FirstOrDefault(m => m.UserId == currentUserId);
                if (membership == null)
                    return ServiceResult.NotFound("You are not a member of this team.");

                // The team is part of the results from now on, even after it is eliminated.
                if (team.Category.Event.Status == EventStatus.Ongoing &&
                    team.Status is not (TeamStatus.Pending or TeamStatus.Rejected))
                    return ServiceResult.Conflict(
                        "RosterLocked", "The event has started, so the members of this team can no longer leave.");

                tellOthers = team.Members.Where(m => m.UserId != currentUserId).Select(m => m.UserId).ToList();

                if (team.LeaderId == currentUserId)
                {
                    if (EventRules.Competing.Contains(team.Status))
                        return ServiceResult.BadRequest(
                            "The leader cannot leave an approved team. Ask an organiser to reject the team if it has to withdraw.");

                    (title, message) = ("Team disbanded", $"Team {team.TeamName} has been disbanded by its leader.");
                    await DisbandAsync(team);
                    return ServiceResult.OkMessage("You have left the team and disbanded it.");
                }

                _context.TeamMembers.Remove(membership);
                await CancelKickRequestsAsync(kr => kr.TeamId == teamId && kr.UserId == currentUserId);
                if (EventRules.Competing.Contains(team.Status) && tellOthers.Count < EventRules.MinTeamSize)
                {
                    team.Status = TeamStatus.Pending;
                    // The leader can change now, and removes members without a judge.
                    await CancelKickRequestsAsync(kr => kr.TeamId == teamId);
                    (title, message) = (
                        "Team needs approval again",
                        $"A member left team {team.TeamName}. It now has fewer than {EventRules.MinTeamSize} members, so it has to be approved again.");
                }
                await _context.SaveChangesAsync();
                return ServiceResult.OkMessage("You have left the team.");
            });

            if (result.Outcome == ServiceOutcome.Ok && title != "" && tellOthers.Count > 0)
                await NotifyAsync(tellOthers, title, message);

            return result;
        }

        /// <summary>
        /// The row stays, marked as withdrawn, because assignments refer to it. Its members
        /// are free to join another team, and its open invitations can no longer be used.
        /// </summary>
        private async Task DisbandAsync(Team team)
        {
            _context.TeamMembers.RemoveRange(team.Members);
            team.Status = TeamStatus.Withdrawn;
            await CancelKickRequestsAsync(kr => kr.TeamId == team.TeamId);

            var pendingInvitations = await _context.TeamInvitations
                .Where(ti => ti.TeamId == team.TeamId && ti.Status == InvitationStatus.Pending)
                .ToListAsync();
            foreach (var invitation in pendingInvitations)
            {
                invitation.Status = InvitationStatus.Cancelled;
                invitation.RespondedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync();
        }

        /// <summary>Closes the open requests to remove a member that no longer make sense. The caller saves.</summary>
        private async Task CancelKickRequestsAsync(Expression<Func<KickRequest, bool>> which)
        {
            var open = await _context.KickRequests.Where(which).Where(kr => kr.Status == "Pending").ToListAsync();
            foreach (var kickRequest in open)
                kickRequest.Status = "Cancelled";
        }
    }
}
