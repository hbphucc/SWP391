using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SEAL.NET.Data;

namespace SEAL.NET.Tests.Support;

/// <summary>
/// Makes two requests overlap in a known order. The first is stopped at the moment of
/// saving, the second comes in, and the first goes on once PostgreSQL reports that the
/// second is waiting for it. Code without a lock lets the second finish instead, and the
/// test then sees the wrong result. Nothing depends on how fast the machine is.
/// </summary>
public sealed class SaveGate : SaveChangesInterceptor
{
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(30);
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        _reached.TrySetResult();
        await _released.Task.WaitAsync(GiveUpAfter, cancellationToken);
        return result;
    }

    public static async Task<(T First, T Second)> OverlapAsync<T>(
        PostgresFixture postgres, Func<ApplicationDbContext, Task<T>> first, Func<ApplicationDbContext, Task<T>> second)
    {
        var gate = new SaveGate();
        var firstRun = RunAsync(postgres.CreateContext(gate), first);
        if (await Task.WhenAny(firstRun, gate._reached.Task) == firstRun)
            throw new InvalidOperationException($"The first request ended without saving: {await firstRun}");

        var secondRun = RunAsync(postgres.CreateContext(), second);
        try
        {
            await UntilWaitingOrDoneAsync(postgres, secondRun);
        }
        finally
        {
            gate._released.TrySetResult();
        }

        return (await firstRun, await secondRun);
    }

    private static async Task<T> RunAsync<T>(ApplicationDbContext db, Func<ApplicationDbContext, Task<T>> request)
    {
        await using (db) return await request(db);
    }

    private static async Task UntilWaitingOrDoneAsync(PostgresFixture postgres, Task request)
    {
        await using var db = postgres.CreateContext();
        using var limit = new CancellationTokenSource(GiveUpAfter);
        while (!request.IsCompleted)
        {
            // Tests that share this database run one after another, so any waiting session is ours.
            var waiting = await db.Database.SqlQuery<int>(
                $"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE cardinality(pg_blocking_pids(pid)) > 0""")
                .SingleAsync(limit.Token);
            if (waiting > 0) return;
            await Task.Delay(10, limit.Token);
        }
    }
}
