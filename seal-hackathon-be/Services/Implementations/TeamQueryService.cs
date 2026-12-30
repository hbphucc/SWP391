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
    /// <summary>Everything that only reads teams, for the people in them, their mentors and their judges.</summary>
    public class TeamQueryService(ApplicationDbContext context) : ITeamQueryService
    {
        /// <summary>
        /// Every team the user is in, one per event. Running events come first, then the ones
        /// still to start, then the past ones. An open team page asks for this every three
        /// seconds, so the few teammates come in the same query instead of one of their own.
        /// </summary>
        public async Task<ServiceResult> GetMyTeamsAsync(Guid userId)
        {
            var teams = await context.Teams.AsNoTracking()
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
                .ToListAsync();

            var teamIds = teams.Select(t => t.TeamId).ToList();
            var categoryIds = teams.Select(t => t.CategoryId).ToList();
            var promptIds = teams
                .Where(t => t.CurrentRound?.PromptDocumentId != null)
                .Select(t => t.CurrentRound!.PromptDocumentId!.Value)
                .ToList();

            var mentors = await context.MentorAssignments.AsNoTracking()
                .Include(ma => ma.Mentor)
                .Where(ma => ma.TeamId != null && teamIds.Contains(ma.TeamId.Value) &&
                             (ma.IsActive || ma.Status == InvitationStatus.Pending))
                .OrderByDescending(ma => ma.AssignedAt)
                .ToListAsync();
            var judges = await context.JudgeAssignments.AsNoTracking()
                .Include(ja => ja.Judge)
                .Where(ja => categoryIds.Contains(ja.CategoryId))
                .ToListAsync();
            // Names only: a prompt file can be large, and this list is read often.
            var promptNames = promptIds.Count == 0
                ? []
                : await context.Documents
                    .Where(d => promptIds.Contains(d.DocumentId))
                    .ToDictionaryAsync(d => d.DocumentId, d => d.FileName);

            return ServiceResult.Ok(teams.Select(team =>
            {
                var showsStaff = ShowsStaff(team);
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
                var promptId = SeesTask(team) ? team.CurrentRound?.PromptDocumentId : null;
                var promptName = promptId == null ? null : promptNames.GetValueOrDefault(promptId.Value);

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
                    promptDocumentId = TaskAccess.IsOpenTo(team) ? promptId : null,
                    promptFileName = promptName,
                    finalRank = team.FinalRank,
                    finalPrize = team.FinalPrize
                };
            }).ToList());
        }

        public async Task<ServiceResult> GetTeamByIdAsync(Guid currentUserId, Guid teamId, bool isPrivileged)
        {
            var team = await context.Teams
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

            var activeMentorAssignment = await context.MentorAssignments
                .Where(ma => ma.TeamId == team.TeamId && ma.IsActive)
                .Include(ma => ma.Mentor)
                .FirstOrDefaultAsync();

            var activeMentor = activeMentorAssignment?.Mentor;

            var pendingMentorInvite = await context.MentorAssignments
                .Where(ma => ma.TeamId == team.TeamId && ma.Status == InvitationStatus.Pending)
                .Include(ma => ma.Mentor)
                .OrderByDescending(ma => ma.AssignedAt)
                .Select(ma => new { ma.Id, ma.Mentor.FullName, ma.AssignedAt })
                .FirstOrDefaultAsync();

            var assignedJudge = await context.JudgeAssignments
                .Where(ja => ja.RoundId == team.CurrentRoundId &&
                    (ja.TeamId == team.TeamId ||
                     (ja.CategoryId == team.CategoryId && ja.TeamId == null)))
                .OrderByDescending(ja => ja.TeamId.HasValue)
                .ThenBy(ja => ja.AssignmentId)
                .Include(ja => ja.Judge)
                .Select(ja => ja.Judge)
                .FirstOrDefaultAsync();

            var hideMentorAndJudge = !ShowsStaff(team);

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
                promptDocumentId = TaskAccess.IsOpenTo(team) || (isPrivileged && SeesTask(team))
                    ? team.CurrentRound?.PromptDocumentId
                    : null,
                promptFileName = SeesTask(team) ? team.CurrentRound?.PromptDocument?.FileName : null,
                finalRank = team.FinalRank,
                finalPrize = team.FinalPrize
            });
        }

        public Task<ServiceResult> GetMentoringTeamsAsync(Guid currentUserId) =>
            ListForStaffAsync(t => context.MentorAssignments.Any(ma =>
                ma.TeamId == t.TeamId && ma.MentorUserId == currentUserId && ma.IsActive));

        public Task<ServiceResult> GetJudgingTeamsAsync(Guid currentUserId) =>
            ListForStaffAsync(t => context.JudgeAssignments.Any(ja =>
                ja.JudgeId == currentUserId &&
                (ja.TeamId == t.TeamId || (ja.TeamId == null && ja.CategoryId == t.CategoryId && ja.RoundId == t.CurrentRoundId))));

        /// <summary>What a mentor and a judge see of their teams.</summary>
        private async Task<ServiceResult> ListForStaffAsync(Expression<Func<Team, bool>> which)
        {
            var teams = await context.Teams
                .Where(which)
                .Include(t => t.Category)
                    .ThenInclude(c => c.Event)
                .Include(t => t.Members)
                    .ThenInclude(m => m.User)
                .Include(t => t.CurrentRound)
                    .ThenInclude(r => r.PromptDocument)
                .ToListAsync();

            return ServiceResult.Ok(teams.Select(team => new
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
                promptDocumentId = SeesTask(team) ? team.CurrentRound?.PromptDocumentId : null,
                promptFileName = SeesTask(team) ? team.CurrentRound?.PromptDocument?.FileName : null,
                finalRank = team.FinalRank,
                finalPrize = team.FinalPrize
            }).ToList());
        }

        public async Task<ServiceResult> GetRecruitingTeamsAsync(Guid currentUserId)
        {
            var teams = await context.Teams
                .Where(t => t.Status == TeamStatus.Pending &&
                            t.Members.Count < EventRules.MaxTeamSize &&
                            !t.Members.Any(m => m.UserId == currentUserId))
                .Select(t => new RecruitingTeamDto
                {
                    TeamId = t.TeamId,
                    TeamName = t.TeamName,
                    CategoryName = t.Category.CategoryName,
                    LeaderName = t.Members
                        .Where(m => m.UserId == t.LeaderId).Select(m => m.User.FullName).FirstOrDefault() ?? "Unknown",
                    MemberCount = t.Members.Count,
                    Members = t.Members.Select(m => m.User.FullName).ToList(),
                    HasPendingRequest = context.TeamInvitations.Any(ti =>
                        ti.TeamId == t.TeamId && ti.InviterUserId == currentUserId &&
                        ti.JoiningUserId == currentUserId && ti.Status == InvitationStatus.Pending)
                })
                .ToListAsync();

            return ServiceResult.Ok(teams);
        }

        public async Task<ServiceResult> SearchMembersAsync(Guid currentUserId, string query, Guid categoryId)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return ServiceResult.Ok(new List<object>());
            }

            var category = await context.Categories.FirstOrDefaultAsync(c => c.CategoryId == categoryId);
            if (category == null)
                return ServiceResult.NotFound("Category not found.");

            var eventId = category.EventId;

            var categoryIdsInSameEvent = await context.Categories
                .Where(c => c.EventId == eventId)
                .Select(c => c.CategoryId)
                .ToListAsync();

            var userIdsAlreadyJoined = await context.TeamMembers
                .Where(tm => categoryIdsInSameEvent.Contains(tm.Team.CategoryId))
                .Select(tm => tm.UserId)
                .ToListAsync();

            var memberRole = await context.Roles.FirstOrDefaultAsync(r => r.Name == "Member");
            if (memberRole == null)
            {
                return ServiceResult.Ok(new List<object>());
            }

            var memberUserIdsQuery = context.Set<IdentityUserRole<Guid>>()
                .Where(ur => ur.RoleId == memberRole.Id)
                .Select(ur => ur.UserId);

            var queryLower = query.Trim().ToLower();

            var matchingUsers = await context.Users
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

        /// <summary>A team that is out of the event no longer sees its mentor and judge.</summary>
        private static bool ShowsStaff(Team team) =>
            team.Status is not (TeamStatus.Rejected or TeamStatus.Eliminated or TeamStatus.Withdrawn);

        /// <summary>
        /// Only teams that were let in are told of the round's task. They see its name at once,
        /// and get the file itself when <see cref="TaskAccess"/> opens it.
        /// </summary>
        private static bool SeesTask(Team team) =>
            team.Status is TeamStatus.Approved or TeamStatus.Active or TeamStatus.Champion;
    }
}
