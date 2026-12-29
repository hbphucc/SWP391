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
    public class TeamService : ITeamService
    {
        private readonly ApplicationDbContext _context;
        private readonly INotificationService _notificationService;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly ILogger<TeamService> _logger;

        public TeamService(
            ApplicationDbContext context,
            INotificationService notificationService,
            UserManager<ApplicationUser> userManager,
            ILogger<TeamService> logger)
        {
            _context = context;
            _notificationService = notificationService;
            _userManager = userManager;
            _logger = logger;
        }

        /// <summary>
        /// Loads the team while nobody else can change it or its event, then applies the
        /// change. Refuses once the event is over, so that its teams stay as they competed.
        /// </summary>
        private Task<ServiceResult> ChangeTeamAsync(Guid teamId, Func<Team, Task<ServiceResult>> change) =>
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
        private Task<ServiceResult> ChangePendingTeamAsync(
            Guid currentUserId, Guid teamId, Func<Team, Task<ServiceResult>> change) =>
            ChangeTeamAsync(teamId, async team =>
            {
                if (team.LeaderId != currentUserId)
                    return ServiceResult.Forbidden();

                return team.Status == TeamStatus.Pending
                    ? await change(team)
                    : ServiceResult.BadRequest("Only a team that is waiting for approval can be changed.");
            });

        private Task NotifyAsync(IEnumerable<Guid> userIds, string title, string message) =>
            AfterCommit.NotifyAsync(
                _context, _logger, () => _notificationService.CreateForUsersAsync(userIds, title, message, "team"));

        private const string AmbiguousUserMessage =
            "More than one user matches this student code or email. Please contact an administrator.";

        // Its own type, so that a database error is never mistaken for this one and
        // shown to the user.
        private sealed class AmbiguousUserException : Exception;

        private async Task<ApplicationUser?> FindUserByStudentCodeOrEmailAsync(string studentCodeOrEmail)
        {
            var normalized = studentCodeOrEmail.Trim().ToLower();

            var matches = await _context.Users
                .Where(u =>
                (u.StudentCode != null && u.StudentCode.ToLower() == normalized) ||
                (u.Email != null && u.Email.ToLower() == normalized))
                .Take(2)
                .ToListAsync();

            if (matches.Count > 1)
                throw new AmbiguousUserException();

            return matches.FirstOrDefault();
        }

        private async Task<ServiceResult?> ValidateRegistrationOpenAsync(Guid categoryId)
        {
            var eventItem = await _context.Categories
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
            var leader = await _userManager.FindByIdAsync(leaderId.ToString());
            if (leader == null)
                return (ServiceResult.NotFound("User not found."), null, []);

            if (!leader.IsApproved)
                return (ServiceResult.BadRequest("Your account is disabled or not allowed to access."), null, []);

            var category = await _context.Categories
                .Include(c => c.Event)
                .FirstOrDefaultAsync(c => c.CategoryId == request.CategoryId);

            if (category == null)
                return (ServiceResult.NotFound("Category not found."), null, []);

            var registrationValidation = await ValidateRegistrationOpenAsync(request.CategoryId);
            if (registrationValidation != null)
                return (registrationValidation, null, []);

            var eventId = category.EventId;

            var memberIdsFromCodes = new List<Guid>();
            var memberCodes = request.MemberStudentCodesOrEmails
                .Concat(request.MemberStudentCodes)
                .Where(code => !string.IsNullOrWhiteSpace(code))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var memberCode in memberCodes)
            {
                ApplicationUser? member;
                try
                {
                    member = await FindUserByStudentCodeOrEmailAsync(memberCode);
                }
                catch (AmbiguousUserException)
                {
                    return (ServiceResult.BadRequest(AmbiguousUserMessage), null, []);
                }

                if (member == null)
                    return (ServiceResult.BadRequest($"No active user found for student code or email: {memberCode}."), null, []);

                memberIdsFromCodes.Add(member.Id);
            }

            var allMemberIds = request.MemberIds
                .Concat(memberIdsFromCodes)
                .Append(leaderId)
                .Distinct()
                .ToList();

            if (allMemberIds.Count < 3 || allMemberIds.Count > 5)
                return (ServiceResult.BadRequest("A team must have 3 to 5 members including the leader."), null, []);

            await _context.Database.ExecuteSqlAsync(EventLock.People([.. allMemberIds]));

            var existingUsers = await _context.Users
                .Where(u => allMemberIds.Contains(u.Id))
                .Select(u => u.Id)
                .ToListAsync();

            if (existingUsers.Count != allMemberIds.Count)
                return (ServiceResult.BadRequest("One or more members do not exist."), null, []);

            var unapprovedUsers = await _context.Users
                .Where(u => allMemberIds.Contains(u.Id) && !u.IsApproved)
                .Select(u => u.FullName)
                .ToListAsync();

            if (unapprovedUsers.Any())
                return (ServiceResult.BadRequest(
                    "One or more members' accounts are disabled or not allowed to access.",
                    new { users = unapprovedUsers }), null, []);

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
                return (ServiceResult.BadRequest(
                    "One or more members already joined a team in this event.",
                    new { users = alreadyJoined }), null, []);

            var teamName = request.TeamName.Trim();
            if (await IsNameTakenAsync(request.CategoryId, teamName))
                return (ServiceResult.BadRequest("Team name already exists in this category."), null, []);

            // Optional inline mentor: resolved and validated BEFORE anything is added
            // to the change tracker. NotificationService shares this scoped
            // DbContext and calls SaveChangesAsync, so any Add() staged before a
            // later validation failure would already be committed by the time we
            // returned BadRequest — leaving a half-created team behind.
            ApplicationUser? mentor = null;
            if (request.MentorId.HasValue)
            {
                mentor = await _userManager.FindByIdAsync(request.MentorId.Value.ToString());
                if (mentor == null)
                    return (ServiceResult.BadRequest("Selected mentor was not found."), null, []);

                if (!mentor.IsApproved)
                    return (ServiceResult.BadRequest("Selected mentor's account is disabled."), null, []);

                if (!await _userManager.IsInRoleAsync(mentor, "Mentor"))
                    return (ServiceResult.BadRequest("Selected user is not a mentor."), null, []);

                // Mentor must have registered for this event (eventId is the team's
                // category's event, resolved above).
                var mentorIsRegistered = await _context.Events
                    .Where(e => e.EventId == eventId)
                    .SelectMany(e => e.RegisteredMentors)
                    .AnyAsync(u => u.Id == mentor.Id);
                if (!mentorIsRegistered)
                    return (ServiceResult.BadRequest("Selected mentor has not registered for this event."), null, []);
            }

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

        /// <summary>
        /// Every team the user is in, one per event. Running events come first, then the ones
        /// still to start, then the past ones.
        /// </summary>
        public async Task<ServiceResult> GetMyTeamsAsync(Guid userId)
        {
            var teams = await _context.Teams.AsNoTracking()
                .Where(t => t.Members.Any(m => m.UserId == userId))
                .Include(t => t.Category)
                    .ThenInclude(c => c.Event)
                .Include(t => t.CurrentRound)
                .Include(t => t.Members)
                    .ThenInclude(m => m.User)
                .OrderBy(t => t.Category.Event.Status == EventStatus.Ongoing ? 0
                    : t.Category.Event.Status == EventStatus.Published ? 1 : 2)
                .ThenByDescending(t => t.Category.Event.StartDate)
                .ThenBy(t => t.TeamId)
                .AsSplitQuery()
                .ToListAsync();

            var teamIds = teams.Select(t => t.TeamId).ToList();
            var categoryIds = teams.Select(t => t.CategoryId).ToList();
            var promptIds = teams.Select(t => t.CurrentRound?.PromptDocumentId).ToList();

            var mentors = await _context.MentorAssignments.AsNoTracking()
                .Include(ma => ma.Mentor)
                .Where(ma => ma.TeamId != null && teamIds.Contains(ma.TeamId.Value) &&
                             (ma.IsActive || ma.Status == InvitationStatus.Pending))
                .OrderByDescending(ma => ma.AssignedAt)
                .ToListAsync();
            var judges = await _context.JudgeAssignments.AsNoTracking()
                .Include(ja => ja.Judge)
                .Where(ja => categoryIds.Contains(ja.CategoryId))
                .ToListAsync();
            // Names only: a prompt file can be large, and this list is read often.
            var promptNames = await _context.Documents
                .Where(d => promptIds.Contains(d.DocumentId))
                .ToDictionaryAsync(d => d.DocumentId, d => d.FileName);

            return ServiceResult.Ok(teams.Select(team =>
            {
                var showsStaff = team.Status is not (TeamStatus.Rejected or TeamStatus.Eliminated or TeamStatus.Withdrawn);
                var mentor = showsStaff ? mentors.Find(ma => ma.TeamId == team.TeamId && ma.IsActive) : null;
                var invite = showsStaff
                    ? mentors.Find(ma => ma.TeamId == team.TeamId && ma.Status == InvitationStatus.Pending)
                    : null;
                // A judge given this team in particular comes before one who has the whole category.
                var judge = showsStaff
                    ? judges
                        .Where(ja => ja.RoundId == team.CurrentRoundId && ja.CategoryId == team.CategoryId &&
                                     (ja.TeamId == null || ja.TeamId == team.TeamId))
                        .OrderByDescending(ja => ja.TeamId.HasValue)
                        .ThenBy(ja => ja.AssignmentId) // of several, the same one on every page load
                        .FirstOrDefault()?.Judge
                    : null;
                var promptId = team.Status is TeamStatus.Approved or TeamStatus.Active or TeamStatus.Champion
                    ? team.CurrentRound?.PromptDocumentId
                    : null;

                return new
                {
                    team.TeamId,
                    team.TeamName,
                    status = team.Status.ToString(),
                    leaderId = team.LeaderId,
                    category = new
                    {
                        team.Category.CategoryId,
                        team.Category.CategoryName,
                        eventId = team.Category.EventId,
                        eventName = team.Category.Event.EventName
                    },
                    currentRound = team.CurrentRound == null ? null : new
                    {
                        team.CurrentRound.RoundId,
                        team.CurrentRound.RoundName,
                        team.CurrentRound.SubmissionDeadline
                    },
                    members = team.Members.Select(m => new
                    {
                        m.UserId,
                        m.User!.FullName,
                        m.User.Email,
                        m.User.StudentCode,
                        m.Role
                    }),
                    mentor = mentor?.Mentor == null ? null : new
                    {
                        id = mentor.Mentor.Id,
                        fullName = mentor.Mentor.FullName,
                        email = mentor.Mentor.Email,
                        schoolName = mentor.Mentor.SchoolName
                    },
                    mentorNotes = mentor?.Notes,
                    pendingMentorInvite = invite?.Mentor == null ? null : new
                    {
                        assignmentId = invite.Id,
                        mentorName = invite.Mentor.FullName,
                        invitedAt = invite.AssignedAt
                    },
                    judge = judge == null ? null : new { id = judge.Id, fullName = judge.FullName, email = judge.Email },
                    eventStatus = team.Category.Event.Status.ToString(),
                    promptDocumentId = promptId,
                    promptFileName = promptId == null ? null : promptNames.GetValueOrDefault(promptId.Value),
                    finalRank = team.FinalRank,
                    finalPrize = team.FinalPrize
                };
            }).ToList());
        }

        public async Task<ServiceResult> GetMentoringTeamsAsync(Guid currentUserId)
        {
            var mentoredTeams = await _context.Teams
                .Where(t => _context.MentorAssignments.Any(ma =>
                    ma.TeamId == t.TeamId && ma.MentorUserId == currentUserId && ma.IsActive))
                .Include(t => t.Category)
                    .ThenInclude(c => c.Event)
                .Include(t => t.CurrentRound)
                .Include(t => t.Members)
                    .ThenInclude(m => m.User)
                .Include(t => t.CurrentRound)
                    .ThenInclude(r => r.PromptDocument)
                .ToListAsync();

            var result = mentoredTeams.Select(team =>
            {
                var hideMentorAndJudge = team.Status == TeamStatus.Rejected ||
                                         team.Status == TeamStatus.Eliminated ||
                                         team.Status == TeamStatus.Withdrawn;

                return new
                {
                    team.TeamId,
                    team.TeamName,
                    status = team.Status.ToString(),
                    leaderId = team.LeaderId,
                    category = new
                    {
                        team.Category!.CategoryId,
                        team.Category.CategoryName,
                        eventName = team.Category.Event?.EventName
                    },
                    currentRound = team.CurrentRound == null ? null : new
                    {
                        team.CurrentRound.RoundId,
                        team.CurrentRound.RoundName,
                        team.CurrentRound.SubmissionDeadline
                    },
                    members = team.Members.Select(m => new
                    {
                        m.UserId,
                        m.User!.FullName,
                        m.User.Email,
                        m.User.StudentCode,
                        m.Role
                    }),
                    eventStatus = team.Category?.Event?.Status.ToString(),
                    promptDocumentId = (team.Status == TeamStatus.Approved || team.Status == TeamStatus.Active || team.Status == TeamStatus.Champion) ? team.CurrentRound?.PromptDocumentId : null,
                    promptFileName = (team.Status == TeamStatus.Approved || team.Status == TeamStatus.Active || team.Status == TeamStatus.Champion) ? team.CurrentRound?.PromptDocument?.FileName : null,
                    finalRank = team.FinalRank,
                    finalPrize = team.FinalPrize
                };
            }).ToList();

            return ServiceResult.Ok(result);
        }

        public async Task<ServiceResult> GetJudgingTeamsAsync(Guid currentUserId)
        {
            var judgingTeams = await _context.Teams
                .Where(t => _context.JudgeAssignments.Any(ja => 
                    ja.JudgeId == currentUserId && 
                    (ja.TeamId == t.TeamId || (ja.TeamId == null && ja.CategoryId == t.CategoryId && ja.RoundId == t.CurrentRoundId))))
                .Include(t => t.Category)
                    .ThenInclude(c => c.Event)
                .Include(t => t.CurrentRound)
                .Include(t => t.Members)
                    .ThenInclude(m => m.User)
                .Include(t => t.CurrentRound)
                    .ThenInclude(r => r.PromptDocument)
                .ToListAsync();

            var result = judgingTeams.Select(team =>
            {
                var hideMentorAndJudge = team.Status == TeamStatus.Rejected ||
                                         team.Status == TeamStatus.Eliminated ||
                                         team.Status == TeamStatus.Withdrawn;

                return new
                {
                    team.TeamId,
                    team.TeamName,
                    status = team.Status.ToString(),
                    leaderId = team.LeaderId,
                    category = new
                    {
                        team.Category!.CategoryId,
                        team.Category.CategoryName,
                        eventName = team.Category.Event?.EventName
                    },
                    currentRound = team.CurrentRound == null ? null : new
                    {
                        team.CurrentRound.RoundId,
                        team.CurrentRound.RoundName,
                        team.CurrentRound.SubmissionDeadline
                    },
                    members = team.Members.Select(m => new
                    {
                        m.UserId,
                        m.User!.FullName,
                        m.User.Email,
                        m.User.StudentCode,
                        m.Role
                    }),
                    eventStatus = team.Category?.Event?.Status.ToString(),
                    promptDocumentId = (team.Status == TeamStatus.Approved || team.Status == TeamStatus.Active || team.Status == TeamStatus.Champion) ? team.CurrentRound?.PromptDocumentId : null,
                    promptFileName = (team.Status == TeamStatus.Approved || team.Status == TeamStatus.Active || team.Status == TeamStatus.Champion) ? team.CurrentRound?.PromptDocument?.FileName : null,
                    finalRank = team.FinalRank,
                    finalPrize = team.FinalPrize
                };
            }).ToList();

            return ServiceResult.Ok(result);
        }

        /// <summary>
        /// Both ways to invite come here, so neither can be used to get around a rule: by
        /// student code or email from the team page, and by picking someone in matchmaking.
        /// </summary>
        public async Task<ServiceResult> InviteMemberAsync(Guid currentUserId, CreateInvitationRequest request)
        {
            var (inviteeId, teamName) = (Guid.Empty, "");

            var result = await ChangePendingTeamAsync(currentUserId, request.TeamId, async team =>
            {
                var registrationClosed = await ValidateRegistrationOpenAsync(team.CategoryId);
                if (registrationClosed != null)
                    return registrationClosed;

                ApplicationUser? user;
                try
                {
                    user = request.InviteeUserId is { } id && id != Guid.Empty
                        ? await _context.Users.FirstOrDefaultAsync(u => u.Id == id)
                        : string.IsNullOrWhiteSpace(request.StudentCodeOrEmail)
                            ? null
                            : await FindUserByStudentCodeOrEmailAsync(request.StudentCodeOrEmail);
                }
                catch (AmbiguousUserException)
                {
                    return ServiceResult.BadRequest(AmbiguousUserMessage);
                }

                if (user == null)
                    return ServiceResult.NotFound("No active user found for that student code or email.");

                await _context.Database.ExecuteSqlAsync(EventLock.People(user.Id));
                var refusal = await RefuseNewMemberAsync(team, user);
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
                ApplicationUser? newLeader;
                try
                {
                    newLeader = await FindUserByStudentCodeOrEmailAsync(request.NewLeaderStudentCodeOrEmail);
                }
                catch (AmbiguousUserException)
                {
                    return ServiceResult.BadRequest(AmbiguousUserMessage);
                }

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

        public async Task<ServiceResult> AddMemberAsync(Guid currentUserId, Guid teamId, AddTeamMemberRequest request)
        {
            var teamName = "";

            var result = await ChangePendingTeamAsync(currentUserId, teamId, async team =>
            {
                var registrationClosed = await ValidateRegistrationOpenAsync(team.CategoryId);
                if (registrationClosed != null)
                    return registrationClosed;

                await _context.Database.ExecuteSqlAsync(EventLock.People(request.UserId));
                var user = await _userManager.FindByIdAsync(request.UserId.ToString());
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

        public async Task<ServiceResult> GetTeamByIdAsync(Guid currentUserId, Guid teamId, bool isPrivileged)
        {
            var team = await _context.Teams
                .Include(t => t.Category)
                    .ThenInclude(c => c.Event)
                .Include(t => t.CurrentRound)
                    .ThenInclude(r => r.PromptDocument)
                .Include(t => t.Members)
                    .ThenInclude(m => m.User)
                .Include(t => t.Submissions)
                    .ThenInclude(s => s.Round)
                .FirstOrDefaultAsync(t => t.TeamId == teamId);

            if (team == null)
                return ServiceResult.NotFound("Team not found.");

            var isMember = team.Members.Any(m => m.UserId == currentUserId);
            if (!isMember && !isPrivileged)
                return ServiceResult.Forbidden();

            var activeMentorAssignment = await _context.MentorAssignments
                .Where(ma => ma.TeamId == team.TeamId && ma.IsActive)
                .Include(ma => ma.Mentor)
                .FirstOrDefaultAsync();

            var activeMentor = activeMentorAssignment?.Mentor;

            var pendingMentorInvite = await _context.MentorAssignments
                .Where(ma => ma.TeamId == team.TeamId && ma.Status == InvitationStatus.Pending)
                .Include(ma => ma.Mentor)
                .OrderByDescending(ma => ma.AssignedAt)
                .Select(ma => new { ma.Id, ma.Mentor.FullName, ma.AssignedAt })
                .FirstOrDefaultAsync();

            var assignedJudge = await _context.JudgeAssignments
                .Where(ja => ja.RoundId == team.CurrentRoundId &&
                    (ja.TeamId == team.TeamId ||
                     (ja.CategoryId == team.CategoryId && ja.TeamId == null)))
                .OrderByDescending(ja => ja.TeamId.HasValue)
                .ThenBy(ja => ja.AssignmentId)
                .Include(ja => ja.Judge)
                .Select(ja => ja.Judge)
                .FirstOrDefaultAsync();

            var hideMentorAndJudge = team.Status == TeamStatus.Rejected ||
                                     team.Status == TeamStatus.Eliminated ||
                                     team.Status == TeamStatus.Withdrawn;

            return ServiceResult.Ok(new
            {
                team.TeamId,
                team.TeamName,
                status = team.Status.ToString(),
                registeredAt = team.CreatedAt.ToString("MMM dd, yyyy"),
                team.EliminationReason,
                team.EliminatedAt,
                category = new
                {
                    team.Category!.CategoryId,
                    team.Category.CategoryName,
                    eventId = team.Category.EventId,
                    eventName = team.Category.Event!.EventName
                },
                currentRound = team.CurrentRound == null ? null : new
                {
                    team.CurrentRound.RoundId,
                    team.CurrentRound.RoundName
                },
                members = team.Members.Select(m => new
                {
                    id = m.UserId,
                    name = m.User!.FullName,
                    email = m.User.Email,
                    role = m.Role,
                    studentCode = m.User.StudentCode,
                    schoolName = m.User.SchoolName,
                    joined = m.User.CreatedAt.ToString("MMM dd")
                }),
                submissions = team.Submissions.Select(s => new
                {
                    s.SubmissionId,
                    s.RepositoryUrl,
                    s.DemoUrl,
                    s.SlideUrl,
                    s.SubmittedAt,
                    roundName = s.Round!.RoundName
                }),
                mentor = (hideMentorAndJudge || activeMentor == null) ? null : new
                {
                    id = activeMentor.Id,
                    fullName = activeMentor.FullName,
                    email = activeMentor.Email,
                    schoolName = activeMentor.SchoolName
                },
                mentorNotes = hideMentorAndJudge ? null : activeMentorAssignment?.Notes,
                pendingMentorInvite = (hideMentorAndJudge || pendingMentorInvite == null) ? null : new
                {
                    assignmentId = pendingMentorInvite.Id,
                    mentorName = pendingMentorInvite.FullName,
                    invitedAt = pendingMentorInvite.AssignedAt
                },
                judge = (hideMentorAndJudge || assignedJudge == null) ? null : new
                {
                    id = assignedJudge.Id,
                    fullName = assignedJudge.FullName,
                    email = assignedJudge.Email
                },
                eventStatus = team.Category?.Event?.Status.ToString(),
                promptDocumentId = (team.Status == TeamStatus.Approved || team.Status == TeamStatus.Active || team.Status == TeamStatus.Champion) ? team.CurrentRound?.PromptDocumentId : null,
                promptFileName = (team.Status == TeamStatus.Approved || team.Status == TeamStatus.Active || team.Status == TeamStatus.Champion) ? team.CurrentRound?.PromptDocument?.FileName : null,
                finalRank = team.FinalRank,
                finalPrize = team.FinalPrize
            });
        }

        /// <summary>An approved team has to keep enough members, or it could no longer have been approved.</summary>
        private static ServiceResult? RefuseIfTooSmallWithoutOne(Team team) =>
            team.Members.Count > EventRules.MinTeamSize
                ? null
                : ServiceResult.Conflict(
                    "TeamTooSmall", $"An approved team needs at least {EventRules.MinTeamSize} members, so nobody can be removed from it.");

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

        public async Task<ServiceResult> GetRecruitingTeamsAsync(Guid currentUserId)
        {
            var teams = await _context.Teams
                .Where(t => t.Status == TeamStatus.Pending)
                .Include(t => t.Category)
                .Include(t => t.Members)
                    .ThenInclude(tm => tm.User)
                .ToListAsync();

            var pendingRequests = await _context.TeamInvitations
                .Where(ti => ti.InviterUserId == currentUserId && ti.JoiningUserId == currentUserId && ti.Status == InvitationStatus.Pending)
                .Select(ti => ti.TeamId)
                .ToListAsync();

            var dtoList = new List<RecruitingTeamDto>();

            foreach (var team in teams)
            {
                if (team.Members.Count >= 5)
                    continue;

                if (team.Members.Any(m => m.UserId == currentUserId))
                    continue;

                var leader = team.Members.FirstOrDefault(m => m.UserId == team.LeaderId)?.User;

                dtoList.Add(new RecruitingTeamDto
                {
                    TeamId = team.TeamId,
                    TeamName = team.TeamName,
                    CategoryName = team.Category?.CategoryName ?? string.Empty,
                    LeaderName = leader?.FullName ?? "Unknown",
                    MemberCount = team.Members.Count,
                    Members = team.Members.Select(m => m.User!.FullName).ToList(),
                    HasPendingRequest = pendingRequests.Contains(team.TeamId)
                });
            }

            return ServiceResult.Ok(dtoList);
        }

        public async Task<ServiceResult> RequestToJoinTeamAsync(Guid currentUserId, Guid teamId)
        {
            var (leaderId, teamName) = (Guid.Empty, "");

            var result = await ChangeTeamAsync(teamId, async team =>
            {
                var registrationClosed = await ValidateRegistrationOpenAsync(team.CategoryId);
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

        /// <summary>The open invitation or join request that would bring this person into the team.</summary>
        private Task<TeamInvitation?> FindPendingAsync(Guid teamId, Guid joiningUserId) =>
            _context.TeamInvitations.FirstOrDefaultAsync(ti =>
                ti.TeamId == teamId && ti.JoiningUserId == joiningUserId && ti.Status == InvitationStatus.Pending);

        public async Task<ServiceResult> SearchMembersAsync(Guid currentUserId, string query, Guid categoryId)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return ServiceResult.Ok(new List<object>());
            }

            var category = await _context.Categories.FirstOrDefaultAsync(c => c.CategoryId == categoryId);
            if (category == null)
                return ServiceResult.NotFound("Category not found.");

            var eventId = category.EventId;

            var categoryIdsInSameEvent = await _context.Categories
                .Where(c => c.EventId == eventId)
                .Select(c => c.CategoryId)
                .ToListAsync();

            var userIdsAlreadyJoined = await _context.TeamMembers
                .Where(tm => categoryIdsInSameEvent.Contains(tm.Team.CategoryId))
                .Select(tm => tm.UserId)
                .ToListAsync();

            var memberRole = await _context.Roles.FirstOrDefaultAsync(r => r.Name == "Member");
            if (memberRole == null)
            {
                return ServiceResult.Ok(new List<object>());
            }

            var memberUserIdsQuery = _context.Set<IdentityUserRole<Guid>>()
                .Where(ur => ur.RoleId == memberRole.Id)
                .Select(ur => ur.UserId);

            var queryLower = query.Trim().ToLower();

            var matchingUsers = await _context.Users
                .Where(u => u.IsApproved &&
                            memberUserIdsQuery.Contains(u.Id) &&
                            u.Id != currentUserId &&
                            !userIdsAlreadyJoined.Contains(u.Id) &&
                            (
                                // Whole address only: a partial match would let
                                // anyone list other people's emails letter by letter.
                                (u.Email != null && u.Email.ToLower() == queryLower) ||
                                (u.StudentCode != null && u.StudentCode.ToLower().Contains(queryLower)) ||
                                // Invitations go out by student code or email,
                                // so a name alone only finds people with a code.
                                (u.StudentCode != null && u.FullName.ToLower().Contains(queryLower))
                            ))
                .OrderBy(u => u.FullName)
                .Select(u => new
                {
                    u.Id,
                    u.FullName,
                    u.StudentCode,
                    u.SchoolName
                })
                .Take(10)
                .ToListAsync();

            return ServiceResult.Ok(matchingUsers);
        }
    }
}
