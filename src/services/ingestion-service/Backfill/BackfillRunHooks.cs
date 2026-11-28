namespace Traverse.IngestionService.Backfill;

/// <summary>Wall clock and waits of the runner and the API, faked in tests.</summary>
public interface IBackfillRunClock
{
    DateTimeOffset UtcNow { get; }
    Task DelayAsync(TimeSpan delay, CancellationToken ct);
}

public sealed class SystemBackfillRunClock : IBackfillRunClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
}

/// <summary>
/// CHG-228 hook for Task 1.5b: re-aggregates our historian's 1-minute rollup over a loop's loaded range (the
/// continuous query looks back only 5 minutes, so backfilled hours never reach the 1-minute tree on their own).
/// The runner calls it in VERIFYING, once the counts match and before LOADED. Task 1.5b registers the real one.
/// </summary>
public interface IRollupRebuilder
{
    Task RebuildAsync(string loopId, long fromMs, long toMs, CancellationToken ct);
}

/// <summary>Default until Task 1.5b: rebuilds nothing.</summary>
public sealed class NoOpRollupRebuilder : IRollupRebuilder
{
    public Task RebuildAsync(string loopId, long fromMs, long toMs, CancellationToken ct) => Task.CompletedTask;
}
