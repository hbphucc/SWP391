using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Team;
using SEAL.NET.Helpers;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;
using System.Data;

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

        private async Task<Team?> GetCurrentUserTeamAsync(Guid userId)
        {
            return await _context.TeamMembers
                .Where(tm => tm.UserId == userId)
                .Include(tm => tm.Team!)
                    .ThenInclude(t => t.Category)
                .Include(tm => tm.Team!)
                    .ThenInclude(t => t.Members)
                        .ThenInclude(m => m.User)
                .Select(tm => tm.Team)
                .FirstOrDefaultAsync();
        }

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

        public async Task<ServiceResult> GetSuggestionsAsync(Guid userId)
        {
            var team = await GetCurrentUserTeamAsync(userId);

            var freeAgents = await ParticipantsQuery()
                .Where(u => u.Id != userId && !_context.TeamMembers.Any(tm => tm.UserId == u.Id))
                .ToListAsync();

            var teammates = team?.Members.Select(m => m.User!).ToList() ?? [];

            var suggestions = freeAgents
                .Select(u => new MatchmakingSuggestionDto
                {
                    Id = u.Id,
                    Name = u.FullName,
                    Role = u.DeveloperRole?.ToString(),
                    Skills = DeveloperProfileOptions.ParseLanguages(u.ProgrammingLanguages),
                    MatchReasons = team == null ? [] : FindMatchReasons(u, teammates)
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

        public async Task<ServiceResult> CreateInvitationAsync(Guid? currentUserIdRaw, CreateInvitationRequest request)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");
            var currentUserId = currentUserIdRaw.Value;
            var team = await GetCurrentUserTeamAsync(currentUserId);

            if (team == null)
                return ServiceResult.NotFound("You have not joined any team yet.");

            if (team.LeaderId != currentUserId)
                return ServiceResult.BadRequest("Only the team leader can invite members.");

            if (team.Status != TeamStatus.Pending)
                return ServiceResult.BadRequest("Cannot modify members after team approval.");

            if (team.Members.Count >= 5)
                return ServiceResult.BadRequest("Your team is already full (maximum 5 members).");

            ApplicationUser? invitee = null;
            if (request.InviteeUserId != null && request.InviteeUserId != Guid.Empty)
            {
                invitee = await _context.Users.FirstOrDefaultAsync(u => u.Id == request.InviteeUserId);
            }
            else if (!string.IsNullOrWhiteSpace(request.StudentCodeOrEmail))
            {
                var normalized = request.StudentCodeOrEmail.Trim().ToLower();
                invitee = await _context.Users.FirstOrDefaultAsync(u =>
                    (u.StudentCode != null && u.StudentCode.ToLower() == normalized) ||
                    (u.Email != null && u.Email.ToLower() == normalized));
            }

            if (invitee == null)
                return ServiceResult.NotFound("Invitee user not found.");

            if (!invitee.IsApproved)
                return ServiceResult.BadRequest("This user's account is disabled or not allowed to access.");

            if (invitee.Id == currentUserId)
                return ServiceResult.BadRequest("You cannot invite yourself.");

            var eventId = team.Category!.EventId;
            var categoryIdsInSameEvent = await _context.Categories
                .Where(c => c.EventId == eventId)
                .Select(c => c.CategoryId)
                .ToListAsync();

            var alreadyJoinedEvent = await _context.TeamMembers
                .Include(tm => tm.Team)
                .AnyAsync(tm =>
                    tm.UserId == invitee.Id &&
                    categoryIdsInSameEvent.Contains(tm.Team!.CategoryId));

            if (alreadyJoinedEvent)
                return ServiceResult.BadRequest("User already joined another team in this event.");

            var existingPending = await _context.TeamInvitations
                .AnyAsync(ti => ti.TeamId == team.TeamId && ti.InviteeUserId == invitee.Id && ti.Status == InvitationStatus.Pending);

            if (existingPending)
                return ServiceResult.BadRequest("You have already sent a pending invitation to this user.");

            var invitation = new TeamInvitation
            {
                TeamId = team.TeamId,
                InviterUserId = currentUserId,
                InviteeUserId = invitee.Id,
                Status = InvitationStatus.Pending,
                Message = request.Message?.Trim(),
                CreatedAt = DateTime.UtcNow
            };

            _context.TeamInvitations.Add(invitation);
            await _context.SaveChangesAsync();

            try
            {
                await _notificationService.CreateAsync(
                    invitee.Id,
                    "Team Invitation",
                    $"You have been invited to join team {team.TeamName}.",
                    "team"
                );
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to notify invitee {InviteeId} about matchmaking invitation for team {TeamId}.", invitee.Id, team.TeamId);
            }

            return ServiceResult.OkMessage("Invitation sent successfully.");
        }

        public async Task<ServiceResult> GetSentInvitationsAsync(Guid? currentUserIdRaw)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");
            var currentUserId = currentUserIdRaw.Value;
            var team = await GetCurrentUserTeamAsync(currentUserId);

            IQueryable<TeamInvitation> query = _context.TeamInvitations
                .Include(ti => ti.Team)
                .Include(ti => ti.InviteeUser)
                .Include(ti => ti.InviterUser);

            if (team != null)
            {
                query = query.Where(ti => ti.TeamId == team.TeamId);
            }
            else
            {
                query = query.Where(ti => ti.InviterUserId == currentUserId);
            }

            var sent = await query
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

        public async Task<ServiceResult> AcceptInvitationAsync(Guid? currentUserIdRaw, Guid id)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");
            var currentUserId = currentUserIdRaw.Value;

            // Two concurrent accept calls (e.g., the same user clicking accept in two
            // tabs across different teams) can otherwise both pass the
            // "user has no team in this event" check before either commits, leading to
            // double-join. Serializable isolation makes the conflicting read-then-write
            // pattern observable to PostgreSQL, which fails one of the two transactions
            // with 40001 (serialization_failure). We retry that loser once and surface
            // a friendly error if it loses again.
            const int maxAttempts = 2;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    return await AcceptInvitationCoreAsync(currentUserId, id);
                }
                catch (Exception ex) when (PostgresErrors.IsSerializationFailure(ex) && attempt < maxAttempts)
                {
                    _logger.LogWarning(ex,
                        "Serialization conflict accepting invitation {InvitationId} for user {UserId} (attempt {Attempt}/{MaxAttempts}); retrying.",
                        id, currentUserId, attempt, maxAttempts);

                    // Reset change tracker before the next attempt so stale entities
                    // from the failed transaction don't poison the retry.
                    foreach (var entry in _context.ChangeTracker.Entries().ToList())
                        entry.State = EntityState.Detached;
                }
                catch (Exception ex) when (PostgresErrors.IsSerializationFailure(ex))
                {
                    _logger.LogWarning(ex,
                        "Serialization conflict accepting invitation {InvitationId} for user {UserId} persisted after {MaxAttempts} attempts; returning conflict.",
                        id, currentUserId, maxAttempts);
                    return ServiceResult.Conflict("Concurrent update", "Could not complete the request due to a concurrent change. Please try again.");
                }
            }

            // Unreachable: the loop returns or throws on the final attempt.
            return ServiceResult.Conflict("Concurrent update", "Could not complete the request due to a concurrent change. Please try again.");
        }

        private async Task<ServiceResult> AcceptInvitationCoreAsync(Guid currentUserId, Guid id)
        {
            // Retrying connections mean EF refuses a transaction opened by hand: a
            // retry has to replay the whole unit, not resume half of one. This layer
            // only covers dropped connections — the caller's loop still handles
            // serialization conflicts, which are a different failure with a different
            // remedy.
            var strategy = _context.Database.CreateExecutionStrategy();
            var replaying = false;

            return await strategy.ExecuteAsync(async () =>
            {
            // A replay starts from the rolled-back database, so entities tracked by
            // the failed attempt describe rows that no longer look like that. The
            // caller's loop drops them for the same reason.
            if (replaying)
                _context.ChangeTracker.Clear();
            replaying = true;

            await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);

            var invitation = await _context.TeamInvitations
                .Include(ti => ti.Team)
                    .ThenInclude(t => t.Category)
                .Include(ti => ti.InviteeUser)
                .FirstOrDefaultAsync(ti => ti.Id == id);

            if (invitation == null)
                return ServiceResult.NotFound("Invitation not found.");

            if (invitation.InviteeUserId != currentUserId)
                return ServiceResult.Forbidden();

            if (invitation.Status != InvitationStatus.Pending)
                return ServiceResult.BadRequest("This invitation is no longer pending.");

            var team = await _context.Teams
                .Include(t => t.Members)
                .FirstOrDefaultAsync(t => t.TeamId == invitation.TeamId);

            if (team == null)
                return ServiceResult.NotFound("Team not found.");

            if (team.Status != TeamStatus.Pending)
                return ServiceResult.BadRequest("This team is already approved and closed to changes.");

            if (team.Members.Count >= 5)
                return ServiceResult.BadRequest("This team is already full (maximum 5 members).");

            var eventId = invitation.Team.Category!.EventId;
            var categoryIdsInSameEvent = await _context.Categories
                .Where(c => c.EventId == eventId)
                .Select(c => c.CategoryId)
                .ToListAsync();

            var isJoinRequest = invitation.Team.LeaderId == invitation.InviteeUserId;
            var targetUserId = isJoinRequest ? invitation.InviterUserId : currentUserId;

            var alreadyJoinedEvent = await _context.TeamMembers
                .AnyAsync(tm =>
                    tm.UserId == targetUserId &&
                    categoryIdsInSameEvent.Contains(tm.Team!.CategoryId));

            if (alreadyJoinedEvent)
                return ServiceResult.BadRequest(isJoinRequest ? "This applicant has already joined another team in this event." : "You have already joined another team in this event.");

            var membership = new TeamMember
            {
                TeamId = team.TeamId,
                UserId = targetUserId,
                Role = "Member"
            };

            _context.TeamMembers.Add(membership);

            invitation.Status = InvitationStatus.Accepted;
            invitation.RespondedAt = DateTime.UtcNow;

            // Cancel the user's other Pending invitations and Pending join requests
            // that target teams in the same event, in one DB-side filter rather than
            // loading-then-filtering in memory.
            var otherPendingInEvent = await _context.TeamInvitations
                .Where(ti => ti.InviteeUserId == targetUserId &&
                             ti.Status == InvitationStatus.Pending &&
                             ti.Id != id &&
                             categoryIdsInSameEvent.Contains(ti.Team.CategoryId))
                .ToListAsync();

            foreach (var otherInvite in otherPendingInEvent)
            {
                otherInvite.Status = InvitationStatus.Rejected;
                otherInvite.RespondedAt = DateTime.UtcNow;
            }

            var otherRequestsInEvent = await _context.TeamInvitations
                .Where(ti => ti.InviterUserId == targetUserId &&
                             ti.Status == InvitationStatus.Pending &&
                             ti.Id != id &&
                             categoryIdsInSameEvent.Contains(ti.Team.CategoryId))
                .ToListAsync();

            foreach (var otherRequest in otherRequestsInEvent)
            {
                otherRequest.Status = InvitationStatus.Rejected;
                otherRequest.RespondedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync();
            await tx.CommitAsync();

            try
            {
                if (isJoinRequest)
                {
                    await _notificationService.CreateAsync(
                        invitation.InviterUserId,
                        "Join Request Accepted",
                        $"Your request to join team {team.TeamName} has been accepted.",
                        "team"
                    );
                }
                else
                {
                    await _notificationService.CreateAsync(
                        team.LeaderId,
                        "Invitation Accepted",
                        $"{invitation.InviteeUser.FullName} accepted your invitation to join {team.TeamName}.",
                        "team"
                    );
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send matchmaking acceptance notification for invitation {InvitationId}.", invitation.Id);
            }

            return ServiceResult.OkMessage(isJoinRequest ? "Join request accepted successfully." : "You have joined the team successfully.");
            });
        }

        public async Task<ServiceResult> RejectInvitationAsync(Guid? currentUserIdRaw, Guid id)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");
            var currentUserId = currentUserIdRaw.Value;

            var invitation = await _context.TeamInvitations
                .Include(ti => ti.Team)
                .Include(ti => ti.InviteeUser)
                .FirstOrDefaultAsync(ti => ti.Id == id);

            if (invitation == null)
                return ServiceResult.NotFound("Invitation not found.");

            if (invitation.InviteeUserId != currentUserId)
                return ServiceResult.Forbidden();

            if (invitation.Status != InvitationStatus.Pending)
                return ServiceResult.BadRequest("This invitation is no longer pending.");

            var isJoinRequest = invitation.Team.LeaderId == invitation.InviteeUserId;

            invitation.Status = InvitationStatus.Rejected;
            invitation.RespondedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            try
            {
                if (isJoinRequest)
                {
                    await _notificationService.CreateAsync(
                        invitation.InviterUserId,
                        "Join Request Declined",
                        $"Your request to join team {invitation.Team.TeamName} has been declined.",
                        "team"
                    );
                }
                else
                {
                    await _notificationService.CreateAsync(
                        invitation.Team.LeaderId,
                        "Invitation Rejected",
                        $"{invitation.InviteeUser.FullName} rejected your invitation to join {invitation.Team.TeamName}.",
                        "team"
                    );
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send matchmaking rejection notification for invitation {InvitationId}.", invitation.Id);
            }

            return ServiceResult.OkMessage(isJoinRequest ? "Join request rejected successfully." : "Invitation rejected successfully.");
        }

        public async Task<ServiceResult> CancelInvitationAsync(Guid? currentUserIdRaw, Guid id)
        {
            if (currentUserIdRaw == null) return ServiceResult.Unauthorized("Invalid authentication token.");
            var currentUserId = currentUserIdRaw.Value;

            var invitation = await _context.TeamInvitations
                .Include(ti => ti.Team)
                .FirstOrDefaultAsync(ti => ti.Id == id);

            if (invitation == null)
                return ServiceResult.NotFound("Invitation not found.");

            if (invitation.InviterUserId != currentUserId && invitation.Team.LeaderId != currentUserId)
                return ServiceResult.Forbidden();

            if (invitation.Status != InvitationStatus.Pending)
                return ServiceResult.BadRequest("This invitation is no longer pending.");

            invitation.Status = InvitationStatus.Cancelled;
            invitation.RespondedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return ServiceResult.OkMessage("Invitation cancelled successfully.");
        }
    }
}
