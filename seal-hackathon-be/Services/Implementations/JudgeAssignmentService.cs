using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Judge;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class JudgeAssignmentService : IJudgeAssignmentService
    {
        private readonly ApplicationDbContext _context;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly INotificationService _notificationService;
        private readonly ILogger<JudgeAssignmentService> _logger;

        public JudgeAssignmentService(
            ApplicationDbContext context, 
            UserManager<ApplicationUser> userManager,
            INotificationService notificationService,
            ILogger<JudgeAssignmentService> logger)
        {
            _context = context;
            _userManager = userManager;
            _notificationService = notificationService;
            _logger = logger;
        }

        public async Task<ServiceResult> GetAssignmentsAsync(Guid? eventId, Guid? roundId)
        {
            var query = _context.JudgeAssignments
                .Include(a => a.Judge)
                .Include(a => a.Round)
                .Include(a => a.Category)
                .Include(a => a.Team)
                .AsQueryable();

            if (eventId.HasValue)
                query = query.Where(a => a.Round.EventId == eventId.Value);
            if (roundId.HasValue)
                query = query.Where(a => a.RoundId == roundId.Value);

            var rawAssignments = await query.ToListAsync();

            var grouped = rawAssignments
                .GroupBy(a => new { a.JudgeId, a.RoundId, a.CategoryId })
                .Select(g => {
                    var first = g.First();
                    // If any assignment in the group has a TeamId, we select those specific teams
                    var assignedTeams = g.Where(a => a.Team != null).Select(a => new { a.Team!.TeamId, a.Team.TeamName }).ToList();
                    
                    return new
                    {
                        AssignmentId = first.AssignmentId,
                        AssignmentIds = g.Select(a => a.AssignmentId).ToList(),
                        IsCategoryWide = !assignedTeams.Any(),
                        judge = new
                        {
                            first.JudgeId,
                            first.Judge!.FullName,
                            first.Judge.Email
                        },
                        round = new
                        {
                            first.RoundId,
                            first.Round!.RoundName
                        },
                        category = new
                        {
                            first.CategoryId,
                            first.Category!.CategoryName,
                            // If assigned to specific teams, show them. Otherwise show all teams in the category.
                            Teams = assignedTeams.Any() 
                                ? assignedTeams 
                                : _context.Teams.Where(t => t.CategoryId == first.CategoryId).Select(t => new { t.TeamId, t.TeamName }).ToList()
                        }
                    };
                })
                .ToList();

            return ServiceResult.Ok(grouped);
        }

        /// <summary>
        /// Replaces what the judge has in this round and track. The lock makes two admins take
        /// turns, and the ids tell the second that the screen they are saving from is old.
        /// </summary>
        public async Task<ServiceResult> CreateAssignmentAsync(CreateJudgeAssignmentRequest request)
        {
            var notice = "";
            var result = await LockedTransaction.RunAsync(
                _context, _logger, EventLock.ToChangeRound(request.RoundId),
                () => TryCreateAssignmentAsync(request, message => notice = message));

            if (result.Outcome == ServiceOutcome.Ok)
                await AfterCommit.NotifyAsync(_context, _logger, () =>
                    _notificationService.CreateAsync(request.JudgeId, "New Judge Assignment", notice, "info"));

            return result;
        }

        private async Task<ServiceResult> TryCreateAssignmentAsync(CreateJudgeAssignmentRequest request, Action<string> setNotice)
        {
            var judge = await _userManager.FindByIdAsync(request.JudgeId.ToString());
            if (judge == null)
                return ServiceResult.NotFound("Judge not found.");

            var isStaff = await _userManager.IsInRoleAsync(judge, "Judge") || await _userManager.IsInRoleAsync(judge, "Mentor") || await _userManager.IsInRoleAsync(judge, "Admin");
            if (!isStaff)
                return ServiceResult.BadRequest("This user is not a staff member.");

            var round = await _context.Rounds.FindAsync(request.RoundId);
            if (round == null)
                return ServiceResult.NotFound("Round not found.");

            var category = await _context.Categories.FindAsync(request.CategoryId);
            if (category == null)
                return ServiceResult.NotFound("Category not found.");

            if (round.EventId != category.EventId)
                return ServiceResult.BadRequest("Round and category must belong to the same event.");

            var existingForJudge = await _context.JudgeAssignments
                .Where(a => a.JudgeId == request.JudgeId && a.RoundId == request.RoundId && a.CategoryId == request.CategoryId)
                .ToListAsync();
            // Every save writes new rows, so the same ids mean that nothing was saved in between.
            if (!existingForJudge.Select(a => a.AssignmentId).ToHashSet().SetEquals(request.ExpectedAssignmentIds ?? []))
                return ServiceResult.Conflict(
                    "AssignmentChanged",
                    "Someone else has changed this judge's assignment. Refresh and check the teams before saving.");

            // The judge must have registered for this event (added themselves via the
            // event registration flow). Having a global staff role is necessary but
            // not sufficient — registration is what scopes a staff member to an event.
            var isRegistered = await _context.Events
                .Where(e => e.EventId == round.EventId)
                .AnyAsync(e => e.RegisteredJudges.Any(u => u.Id == request.JudgeId) || e.RegisteredMentors.Any(u => u.Id == request.JudgeId));
            if (!isRegistered)
                return ServiceResult.BadRequest("Selected staff member has not registered for this event.");

            var isOnRoster = await _context.RoundStaffAssignments.AnyAsync(a =>
                a.UserId == request.JudgeId && a.RoundId == request.RoundId && a.Role == RoundStaffRole.Judge && a.IsActive);
            if (!isOnRoster)
                return ServiceResult.BadRequest("Add this judge to the selected round roster before assigning teams.");

            // Resolve and validate every requested team up front, in ONE query.
            // This must happen before the RemoveRange calls below: those mark the
            // existing assignments as Deleted on the shared scoped DbContext, so a
            // validation failure after that point would leave pending deletes that
            // any later SaveChangesAsync in the same request would flush.
            var requestedTeams = new List<Team>();
            if (request.TeamIds != null && request.TeamIds.Any())
            {
                requestedTeams = await _context.Teams
                    .Where(t => request.TeamIds.Contains(t.TeamId) && t.CurrentRoundId == request.RoundId)
                    .ToListAsync();

                // Cast to Guid? so "no invalid id" is distinguishable from an id that
                // is itself Guid.Empty — FirstOrDefault on Guid returns Guid.Empty for
                // both, which would let an empty id slip through unreported.
                var invalidTeamId = request.TeamIds
                    .Select(id => (Guid?)id)
                    .FirstOrDefault(id => !requestedTeams.Any(t => t.TeamId == id && t.CategoryId == request.CategoryId));

                if (invalidTeamId.HasValue)
                    return ServiceResult.BadRequest($"Team with ID {invalidTeamId.Value} is not in the selected category or is not active in this round.");

                // Caught here as well as at scoring time so the organiser finds out
                // while assigning, not when the judge is blocked mid-review.
                var mentored = await ConflictOfInterest.MentoredTeamsAmongAsync(
                    _context, request.JudgeId, request.TeamIds);

                if (mentored.Count > 0)
                {
                    var names = requestedTeams
                        .Where(t => mentored.Contains(t.TeamId))
                        .Select(t => t.TeamName);

                    return ServiceResult.BadRequest(
                        $"This judge mentors {string.Join(", ", names)} and cannot be assigned to score them.");
                }
            }
            else
            {
                // Category-wide assignment: check if judge mentors any team in this category
                var categoryTeamIds = await _context.Teams
                    .Where(t => t.CategoryId == request.CategoryId && t.CurrentRoundId == request.RoundId)
                    .Select(t => t.TeamId)
                    .ToListAsync();

                if (categoryTeamIds.Any())
                {
                    var mentoredInCategory = await ConflictOfInterest.MentoredTeamsAmongAsync(
                        _context, request.JudgeId, categoryTeamIds);

                    if (mentoredInCategory.Count > 0)
                    {
                        var names = await _context.Teams
                            .Where(t => mentoredInCategory.Contains(t.TeamId))
                            .Select(t => t.TeamName)
                            .ToListAsync();

                        return ServiceResult.BadRequest(
                            $"This judge mentors {string.Join(", ", names)} in this track and cannot be assigned category-wide.");
                    }
                }
            }

            // Remove existing assignments for this specific judge, round, and category combination
            // (to update or replace this judge's assigned teams without overwriting assignments of other judges).
            _context.JudgeAssignments.RemoveRange(existingForJudge);

            // Create assignments
            if (request.TeamIds != null && request.TeamIds.Any())
            {
                // Iterating the resolved teams (rather than the raw request ids) also
                // collapses duplicate ids into a single assignment per team.
                foreach (var team in requestedTeams)
                {
                    var assignment = new JudgeAssignment
                    {
                        JudgeId = request.JudgeId,
                        RoundId = request.RoundId,
                        CategoryId = request.CategoryId,
                        TeamId = team.TeamId
                    };
                    _context.JudgeAssignments.Add(assignment);
                }

                string teamNamesStr = string.Join(", ", requestedTeams.Select(t => t.TeamName));
                setNotice($"You have been assigned to manage/grade the following teams in {category.CategoryName} for {round.RoundName}: {teamNamesStr}.");
            }
            else
            {
                // Category-wide assignment (TeamId is null)
                var assignment = new JudgeAssignment
                {
                    JudgeId = request.JudgeId,
                    RoundId = request.RoundId,
                    CategoryId = request.CategoryId,
                    TeamId = null
                };
                _context.JudgeAssignments.Add(assignment);

                setNotice($"You have been assigned to manage/grade all teams in {category.CategoryName} for {round.RoundName}.");
            }

            await _context.SaveChangesAsync();

            return ServiceResult.Ok(new
            {
                message = "Judge assigned successfully."
            });
        }

        public Task<ServiceResult> DeleteAssignmentAsync(Guid assignmentId) =>
            LockedTransaction.RunAsync(
                _context, _logger, EventLock.ToChangeJudgeAssignment(assignmentId), () => TryDeleteAssignmentAsync(assignmentId));

        private async Task<ServiceResult> TryDeleteAssignmentAsync(Guid assignmentId)
        {
            var assignment = await _context.JudgeAssignments.FindAsync(assignmentId);

            if (assignment == null)
                return ServiceResult.NotFound("Assignment not found.");

            // Remove all assignments in this group (JudgeId, RoundId, CategoryId)
            var group = await _context.JudgeAssignments
                .Where(a => a.JudgeId == assignment.JudgeId && a.RoundId == assignment.RoundId && a.CategoryId == assignment.CategoryId)
                .ToListAsync();

            _context.JudgeAssignments.RemoveRange(group);
            await _context.SaveChangesAsync();

            return ServiceResult.OkMessage("Judge assignment removed successfully.");
        }
    }
}
