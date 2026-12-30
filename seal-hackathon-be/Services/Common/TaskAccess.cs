using System.Linq.Expressions;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;

namespace SEAL.NET.Services.Common
{
    /// <summary>
    /// When a team gets the task of its current round. All teams get it at the same moment, when
    /// the event starts, as at the opening ceremony. Admins, judges and mentors see it before.
    /// </summary>
    public static class TaskAccess
    {
        public static readonly Expression<Func<Team, bool>> IsOpenToTeam = team =>
            (team.Status == TeamStatus.Approved || team.Status == TeamStatus.Active || team.Status == TeamStatus.Champion) &&
            (team.Category.Event.Status == EventStatus.Ongoing || team.Category.Event.Status == EventStatus.Completed);

        private static readonly Func<Team, bool> Check = IsOpenToTeam.Compile();

        /// <summary>The team has to be loaded with its category and event.</summary>
        public static bool IsOpenTo(Team team) => Check(team);
    }
}
