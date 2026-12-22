using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SEAL.NET.Tests.Support;

/// <summary>
/// Holds the first save of each request until all of them have finished reading, so
/// a check-then-write race happens on every run instead of once in a while. Later
/// saves, such as a retry, pass straight through.
/// </summary>
public sealed class SaveBarrier(int participants) : SaveChangesInterceptor
{
    private readonly TaskCompletionSource _everyoneArrived =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _arrived) == participants)
            _everyoneArrived.SetResult();

        await _everyoneArrived.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        return result;
    }
}
