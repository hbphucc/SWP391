using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.Models.Entities;

namespace SEAL.NET.Services.Common
{
    /// <summary>
    /// A mentor coaches a team toward the thing being marked, so letting them also
    /// mark it undermines the fairness the whole system exists to provide — and
    /// this project's research question is precisely about scoring fairness.
    ///
    /// One definition, used both when assignments are created and again when a
    /// score is saved. The second check is not redundant: assignments can be
    /// category-wide (JudgeAssignment.TeamId is null), so a judge can legitimately
    /// hold an assignment that happens to cover a team they mentor.
    /// </summary>
    public static class ConflictOfInterest
    {
        /// <summary>True when this user is the acting mentor of this team.</summary>
        public static Task<bool> MentorsTeamAsync(ApplicationDbContext db, Guid userId, Guid teamId)
            => db.MentorAssignments.AnyAsync(ma =>
                ma.MentorUserId == userId &&
                ma.TeamId == teamId &&
                // Pending or rejected invitations do not make someone a mentor.
                ma.IsActive);

        /// <summary>
        /// True when this user is assigned to judge this team, by name or with its whole track.
        /// In any round, like the check below: whoever becomes its mentor can no longer score it.
        /// </summary>
        public static Task<bool> JudgesTeamAsync(ApplicationDbContext db, Guid userId, Team team)
            => db.JudgeAssignments.AnyAsync(ja =>
                ja.JudgeId == userId &&
                ja.CategoryId == team.CategoryId &&
                (ja.TeamId == null || ja.TeamId == team.TeamId));

        /// <summary>Teams this user mentors, out of the ones given.</summary>
        public static Task<List<Guid>> MentoredTeamsAmongAsync(
            ApplicationDbContext db, Guid userId, IEnumerable<Guid> teamIds)
        {
            var ids = teamIds.ToList();
            // Deliberately not filtered by round. Having coached a team in an earlier
            // round still leaves someone too close to judge it later, so a conflict
            // once raised stays raised for the rest of the event.
            return db.MentorAssignments
                .Where(ma => ma.MentorUserId == userId
                    && ma.IsActive
                    && ma.TeamId != null
                    && ids.Contains(ma.TeamId.Value))
                .Select(ma => ma.TeamId!.Value)
                .Distinct()
                .ToListAsync();
        }
    }
}
