using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SEAL.NET.Tests.Support;

/// <summary>
/// Holds the first save of each request until all of them have finished reading, so
/// a check-then-write race happens on every run instead of once in a while. Later
/// saves, such as a retry, pass straight through.
/// <para>
/// Code that locks before reading never lets a second request get that far. Give those
/// tests a <paramref name="patience"/>: long enough for the others to arrive if nothing
/// stopped them, after which the first save goes ahead.
/// </para>
/// </summary>
public sealed class SaveBarrier(int participants, TimeSpan? patience = null) : SaveChangesInterceptor
{
    private readonly TaskCompletionSource _everyoneArrived =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _arrived) == participants)
            _everyoneArrived.TrySetResult();

        if (patience is { } limit)
            await Task.WhenAny(_everyoneArrived.Task, Task.Delay(limit, cancellationToken));
        else
            await _everyoneArrived.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        return result;
    }
}
