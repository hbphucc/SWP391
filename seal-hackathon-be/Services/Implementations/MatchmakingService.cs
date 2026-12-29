using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Team;
using SEAL.NET.Helpers;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class MatchmakingService : IMatchmakingService
    {
        private const int MaxFreeAgents = 50;
        private const int MaxSuggestions = 10;

        private readonly ApplicationDbContext _context;
        private readonly INotificationService _notificationService;
        private readonly ILogger<MatchmakingService> _logger;

        public MatchmakingService(
            ApplicationDbContext context,
            INotificationService notificationService,
            ILogger<MatchmakingService> logger)
        {
            _context = context;
            _notificationService = notificationService;
            _logger = logger;
        }

        /// <summary>The team with its members' profiles, or null when the user is not in it.</summary>
        private Task<Team?> FindOwnTeamAsync(Guid userId, Guid teamId) => _context.Teams
            .Include(t => t.Category)
            .Include(t => t.Members)
                .ThenInclude(m => m.User)
            .FirstOrDefaultAsync(t => t.TeamId == teamId && t.Members.Any(m => m.UserId == userId));

        /// <summary>Approved participants, leaving out organisers, judges and mentors.</summary>
        private IQueryable<ApplicationUser> ParticipantsQuery()
        {
            var staffIds = _context.UserRoles
                .Where(ur => _context.Roles.Any(r =>
                    r.Id == ur.RoleId && (r.Name == "Admin" || r.Name == "Judge" || r.Name == "Mentor")))
                .Select(ur => ur.UserId);

            return _context.Users.Where(u => u.IsApproved && !staffIds.Contains(u.Id));
        }

        public async Task<ServiceResult> GetFreeAgentsAsync(Guid? eventId, Guid? categoryId, string? search, string? role)
        {
            if (categoryId != null && categoryId != Guid.Empty)
            {
                eventId = await _context.Categories
                    .Where(c => c.CategoryId == categoryId)
                    .Select(c => (Guid?)c.EventId)
                    .FirstOrDefaultAsync();
                if (eventId == null)
                    return ServiceResult.NotFound("Category not found.");
            }

            // Without an event, a free agent is someone who is in no team at all.
            var taken = _context.TeamMembers.AsQueryable();
            if (eventId != null && eventId != Guid.Empty)
                taken = taken.Where(tm => tm.Team!.Category!.EventId == eventId);

            var query = ParticipantsQuery().Where(u => !taken.Any(tm => tm.UserId == u.Id));

            if (!string.IsNullOrWhiteSpace(role))
            {
                if (!Enum.TryParse<DeveloperRole>(role.Trim(), ignoreCase: true, out var developerRole)
                    || !Enum.IsDefined(developerRole))
                    return ServiceResult.BadRequest("Role must be one of: Backend, Frontend, Fullstack.");

                query = query.Where(u => u.DeveloperRole == developerRole);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLower();
                query = query.Where(u =>
                    u.FullName.ToLower().Contains(term) ||
                    (u.StudentCode != null && u.StudentCode.ToLower().Contains(term)) ||
                    (u.SchoolName != null && u.SchoolName.ToLower().Contains(term)) ||
                    (u.ProgrammingLanguages != null && u.ProgrammingLanguages.ToLower().Contains(term)));
            }

            var users = await query
                .OrderBy(u => u.FullName).ThenBy(u => u.Id)
                .Take(MaxFreeAgents)
                .ToListAsync();

            return ServiceResult.Ok(users.Select(u => new FreeAgentDto
            {
                Id = u.Id,
                Name = u.FullName,
                StudentCode = u.StudentCode,
                SchoolName = u.SchoolName,
                StudentType = u.StudentType?.ToString() ?? "External",
                Role = u.DeveloperRole?.ToString(),
                Skills = DeveloperProfileOptions.ParseLanguages(u.ProgrammingLanguages)
            }).ToList());
        }

        public async Task<ServiceResult> GetSuggestionsAsync(Guid userId, Guid teamId)
        {
            var team = await FindOwnTeamAsync(userId, teamId);
            if (team == null)
                return ServiceResult.NotFound("Team not found.");

            // Free in this event. A team in another event does not stop anyone from joining.
            var eventId = team.Category.EventId;
            var freeAgents = await ParticipantsQuery()
                .Where(u => !_context.TeamMembers.Any(tm => tm.UserId == u.Id && tm.Team!.Category.EventId == eventId))
                .ToListAsync();

            var teammates = team.Members.Select(m => m.User!).ToList();

            var suggestions = freeAgents
                .Select(u => new MatchmakingSuggestionDto
                {
                    Id = u.Id,
                    Name = u.FullName,
                    Role = u.DeveloperRole?.ToString(),
                    Skills = DeveloperProfileOptions.ParseLanguages(u.ProgrammingLanguages),
                    MatchReasons = FindMatchReasons(u, teammates)
                })
                .OrderByDescending(s => s.MatchReasons.Count)
                .ThenBy(s => s.Name)
                .Take(MaxSuggestions)
                .ToList();

            return ServiceResult.Ok(suggestions);
        }

        /// <summary>
        /// What a candidate would bring to the team, using only what people wrote in
        /// their own profiles. No reason is given for anything left blank.
        /// </summary>
        private static List<string> FindMatchReasons(ApplicationUser candidate, List<ApplicationUser> teammates)
        {
            var reasons = new List<string>();

            var covered = teammates.Select(t => t.DeveloperRole).ToHashSet();
            var fillsRole = candidate.DeveloperRole switch
            {
                DeveloperRole.Backend or DeveloperRole.Frontend =>
                    !covered.Contains(candidate.DeveloperRole) && !covered.Contains(DeveloperRole.Fullstack),
                DeveloperRole.Fullstack =>
                    !covered.Contains(DeveloperRole.Fullstack)
                    && !(covered.Contains(DeveloperRole.Backend) && covered.Contains(DeveloperRole.Frontend)),
                _ => false
            };
            if (fillsRole)
                reasons.Add($"Your team has no {candidate.DeveloperRole} developer");

            var teamSkills = teammates
                .SelectMany(t => DeveloperProfileOptions.ParseLanguages(t.ProgrammingLanguages))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newSkills = DeveloperProfileOptions.ParseLanguages(candidate.ProgrammingLanguages)
                .Where(skill => !teamSkills.Contains(skill))
                .ToList();
            if (newSkills.Count > 0)
                reasons.Add($"Adds {string.Join(", ", newSkills)}");

            if (!string.IsNullOrWhiteSpace(candidate.SchoolName)
                && teammates.Any(t => string.Equals(t.SchoolName, candidate.SchoolName, StringComparison.OrdinalIgnoreCase)))
                reasons.Add($"Same university ({candidate.SchoolName})");

            return reasons;
        }

        public async Task<ServiceResult> GetSentInvitationsAsync(Guid? currentUserIdRaw)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");
            var currentUserId = currentUserIdRaw.Value;

            // What a team sent, for its members, plus the user's own requests to join others.
            var sent = await _context.TeamInvitations
                .Where(ti => ti.InviterUserId == currentUserId ||
                             (ti.InviterUserId == ti.Team.LeaderId && ti.Team.Members.Any(m => m.UserId == currentUserId)))
                .OrderByDescending(ti => ti.CreatedAt)
                .Select(ti => new InvitationResponseDto
                {
                    Id = ti.Id,
                    TeamId = ti.TeamId,
                    TeamName = ti.Team.TeamName,
                    InviterUserId = ti.InviterUserId,
                    InviterUserName = ti.InviterUser.FullName,
                    InviteeUserId = ti.InviteeUserId,
                    InviteeUserName = ti.InviteeUser.FullName,
                    Status = ti.Status.ToString(),
                    Message = ti.Message,
                    CreatedAt = ti.CreatedAt,
                    RespondedAt = ti.RespondedAt
                })
                .ToListAsync();

            return ServiceResult.Ok(sent);
        }

        public async Task<ServiceResult> GetReceivedInvitationsAsync(Guid? currentUserIdRaw)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");
            var currentUserId = currentUserIdRaw.Value;

            var received = await _context.TeamInvitations
                .Include(ti => ti.Team)
                .Include(ti => ti.InviteeUser)
                .Include(ti => ti.InviterUser)
                .Where(ti => ti.InviteeUserId == currentUserId)
                .OrderByDescending(ti => ti.CreatedAt)
                .Select(ti => new InvitationResponseDto
                {
                    Id = ti.Id,
                    TeamId = ti.TeamId,
                    TeamName = ti.Team.TeamName,
                    InviterUserId = ti.InviterUserId,
                    InviterUserName = ti.InviterUser.FullName,
                    InviteeUserId = ti.InviteeUserId,
                    InviteeUserName = ti.InviteeUser.FullName,
                    Status = ti.Status.ToString(),
                    Message = ti.Message,
                    CreatedAt = ti.CreatedAt,
                    RespondedAt = ti.RespondedAt
                })
                .ToListAsync();

            return ServiceResult.Ok(received);
        }

        private Task NotifyAsync(Guid userId, string title, string message) =>
            AfterCommit.NotifyAsync(
                _context, _logger, () => _notificationService.CreateAsync(userId, title, message, "team"));

        /// <summary>
        /// Loads a pending invitation while nobody else can answer it or change its team, then
        /// applies the answer. Returns the invitation too, to tell the other side about it.
        /// </summary>
        private async Task<(ServiceResult Result, TeamInvitation Invitation)> AnswerAsync(
            Guid invitationId, Func<TeamInvitation, bool> isAllowed, Func<TeamInvitation, Task<ServiceResult>> answer)
        {
            TeamInvitation? invitation = null;
            var result = await LockedTransaction.RunAsync(
                _context, _logger, EventLock.ToAnswerInvitation(invitationId), async () =>
                {
                    invitation = await _context.TeamInvitations
                        .Include(ti => ti.Team)
                            .ThenInclude(t => t.Members)
                        .Include(ti => ti.Team)
                            .ThenInclude(t => t.Category)
                                .ThenInclude(c => c.Event)
                        .Include(ti => ti.InviteeUser)
                        .FirstOrDefaultAsync(ti => ti.Id == invitationId);

                    if (invitation == null)
                        return ServiceResult.NotFound("Invitation not found.");

                    if (!isAllowed(invitation))
                        return ServiceResult.Forbidden();

                    return invitation.Status == InvitationStatus.Pending
                        ? await answer(invitation)
                        : ServiceResult.BadRequest("This invitation is no longer pending.");
                });
            return (result, invitation!);
        }

        /// <summary>Someone asking to join is stored as an invitation to the leader.</summary>
        private static bool IsJoinRequest(TeamInvitation invitation) =>
            invitation.Team.LeaderId == invitation.InviteeUserId;

        private static void Close(TeamInvitation invitation, InvitationStatus status)
        {
            invitation.Status = status;
            invitation.RespondedAt = DateTime.UtcNow;
        }

        public async Task<ServiceResult> AcceptInvitationAsync(Guid? currentUserIdRaw, Guid id)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");

            var (result, invitation) = await AnswerAsync(
                id, ti => ti.InviteeUserId == currentUserIdRaw, TryAcceptAsync);
            if (result.Outcome != ServiceOutcome.Ok)
                return result;

            var teamName = invitation.Team.TeamName;
            if (IsJoinRequest(invitation))
                await NotifyAsync(
                    invitation.InviterUserId,
                    "Join Request Accepted",
                    $"Your request to join team {teamName} has been accepted.");
            else
                await NotifyAsync(
                    invitation.Team.LeaderId,
                    "Invitation Accepted",
                    $"{invitation.InviteeUser.FullName} accepted your invitation to join {teamName}.");

            return result;
        }

        private async Task<ServiceResult> TryAcceptAsync(TeamInvitation invitation)
        {
            var team = invitation.Team;
            var over = EventRules.RefuseIfOver(team.Category.Event.Status);
            if (over != null)
                return over;

            if (team.Status != TeamStatus.Pending)
                return ServiceResult.BadRequest("This team is already approved and closed to changes.");

            if (team.Members.Count >= EventRules.MaxTeamSize)
                return ServiceResult.BadRequest($"This team is already full (maximum {EventRules.MaxTeamSize} members).");

            var isJoinRequest = IsJoinRequest(invitation);
            var joiningId = isJoinRequest ? invitation.InviterUserId : invitation.InviteeUserId;
            await _context.Database.ExecuteSqlAsync(EventLock.PersonJoining(joiningId));

            var eventId = team.Category.EventId;
            if (await _context.TeamMembers.AnyAsync(tm => tm.UserId == joiningId && tm.Team!.Category.EventId == eventId))
                return ServiceResult.BadRequest(isJoinRequest
                    ? "This applicant has already joined another team in this event."
                    : "You have already joined another team in this event.");

            _context.TeamMembers.Add(new TeamMember { TeamId = team.TeamId, UserId = joiningId, Role = "Member" });
            Close(invitation, InvitationStatus.Accepted);

            // Whatever else this person was asked, or asked for, in the same event is settled.
            var others = await _context.TeamInvitations
                .Where(ti => (ti.InviteeUserId == joiningId || ti.InviterUserId == joiningId) &&
                             ti.Status == InvitationStatus.Pending &&
                             ti.Id != invitation.Id &&
                             ti.Team.Category.EventId == eventId)
                .ToListAsync();
            foreach (var other in others)
                Close(other, InvitationStatus.Rejected);

            await _context.SaveChangesAsync();
            return ServiceResult.OkMessage(
                isJoinRequest ? "Join request accepted successfully." : "You have joined the team successfully.");
        }

        public async Task<ServiceResult> RejectInvitationAsync(Guid? currentUserIdRaw, Guid id)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");

            var (result, invitation) = await AnswerAsync(id, ti => ti.InviteeUserId == currentUserIdRaw, async ti =>
            {
                Close(ti, InvitationStatus.Rejected);
                await _context.SaveChangesAsync();
                return ServiceResult.OkMessage(
                    IsJoinRequest(ti) ? "Join request rejected successfully." : "Invitation rejected successfully.");
            });
            if (result.Outcome != ServiceOutcome.Ok)
                return result;

            var teamName = invitation.Team.TeamName;
            if (IsJoinRequest(invitation))
                await NotifyAsync(
                    invitation.InviterUserId,
                    "Join Request Declined",
                    $"Your request to join team {teamName} has been declined.");
            else
                await NotifyAsync(
                    invitation.Team.LeaderId,
                    "Invitation Rejected",
                    $"{invitation.InviteeUser.FullName} rejected your invitation to join {teamName}.");

            return result;
        }

        public async Task<ServiceResult> CancelInvitationAsync(Guid? currentUserIdRaw, Guid id)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");

            var (result, _) = await AnswerAsync(
                id,
                ti => ti.InviterUserId == currentUserIdRaw || ti.Team.LeaderId == currentUserIdRaw,
                async ti =>
                {
                    Close(ti, InvitationStatus.Cancelled);
                    await _context.SaveChangesAsync();
                    return ServiceResult.OkMessage("Invitation cancelled successfully.");
                });
            return result;
        }
    }
}
