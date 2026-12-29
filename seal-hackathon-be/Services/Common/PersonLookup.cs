using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.Models.Entities;

namespace SEAL.NET.Services.Common
{
    public static class PersonLookup
    {
        /// <summary>
        /// Finds the person with this student code or email. Refuses when it fits two people,
        /// because one of them would be chosen by chance. Finding nobody is not a refusal:
        /// what to say about that depends on the caller.
        /// </summary>
        public static async Task<(ApplicationUser? Person, ServiceResult? Refusal)> FindAsync(
            ApplicationDbContext db, string studentCodeOrEmail)
        {
            var normalized = studentCodeOrEmail.Trim().ToLower();

            var matches = await db.Users
                .Where(u =>
                    (u.StudentCode != null && u.StudentCode.ToLower() == normalized) ||
                    (u.Email != null && u.Email.ToLower() == normalized))
                .Take(2)
                .ToListAsync();

            return matches.Count > 1
                ? (null, ServiceResult.BadRequest(
                    "More than one user matches this student code or email. Please contact an administrator."))
                : (matches.FirstOrDefault(), null);
        }
    }
}
