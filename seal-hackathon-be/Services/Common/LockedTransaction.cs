using System.Data;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;

namespace SEAL.NET.Services.Common
{
    public static class LockedTransaction
    {
        /// <summary>
        /// Locks the rows a decision depends on, then runs the work. A second request that
        /// needs the same rows waits, and then reads what the first one saved. Requests for
        /// other rows are not held up. Commits only when <paramref name="work"/> succeeds.
        /// <para>
        /// This has to be ReadCommitted: a stricter level would keep reading the data as it
        /// was before the wait. The work may run again after a dropped connection, so it
        /// must load everything itself, and notifications must wait until this returns.
        /// </para>
        /// </summary>
        public static async Task<ServiceResult> RunAsync(
            ApplicationDbContext db, ILogger logger, FormattableString lockRows, Func<Task<ServiceResult>> work)
        {
            try
            {
                return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    db.ChangeTracker.Clear();
                    await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                    await db.Database.ExecuteSqlAsync(lockRows);

                    var result = await work();
                    if (result.Outcome is ServiceOutcome.Ok or ServiceOutcome.Created)
                        await transaction.CommitAsync();
                    else
                        db.ChangeTracker.Clear();

                    return result;
                });
            }
            catch (Exception ex) when (PostgresErrors.IsSerializationFailure(ex))
            {
                logger.LogWarning(ex, "Gave up after repeated clashes with other requests.");
                db.ChangeTracker.Clear();
                return ServiceResult.ConcurrentUpdate();
            }
        }
    }
}
