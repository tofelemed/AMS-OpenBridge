using System.Collections.Concurrent;

namespace Traverse.CplmApi.Services;

/// <summary>
/// The live event-frame service's position for one loop and window kind: the newest window end it has applied since this
/// process started (null = none yet), when the process started, and whether it has run long enough (two 15-minute marks)
/// that "none yet" means no live result flows for that loop and kind.
/// </summary>
public readonly record struct LiveEpisodePosition(DateTime? LatestApplied, DateTime Since, bool Settled);

/// <summary>
/// CHG-235 (data-gap backfill, Task 4.1) - one writer at a time for the episodes of a loop and window kind.
///
/// CplmEventFrameService applies every live verdict through <see cref="ApplyLiveAsync"/>; a backfill's episode rebuild
/// (Backfill/BackfillEpisodeRebuilder) runs through <see cref="RebuildAsync"/> holding the same gate. A live verdict that
/// arrives meanwhile waits, then lands on the rebuilt episodes - never lost. The rebuild never applies a live verdict twice:
/// it writes only when the stored results end exactly at the window the live service applied last
/// (<see cref="Backfill.BackfillEpisodePlanner.InStepWithLive"/>), and waits otherwise.
///
/// In process: the frame consumer and the backfill monitor run in the same cplm-api instance (both under
/// Cplm:ConsumersEnabled; the frame group is single-member). Uncontended, a live verdict only takes a free semaphore.
/// </summary>
public sealed class EpisodeWriteGate
{
    /// <summary>Two 15-minute marks: a loop that emits results has been heard from by then.</summary>
    public static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<(string Loop, string Kind), SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<(string Loop, string Kind), DateTime> _applied = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly DateTimeOffset _started;

    public EpisodeWriteGate(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _started = _clock();
    }

    /// <summary>The live service applies one verdict holding the gate; its window is recorded as the newest applied only when
    /// <paramref name="apply"/> succeeded. A verdict whose apply failed is not recorded: CHG-238 - on a transient database error
    /// the frame consumer seeks back and applies it again (recorded then); a verdict refused for good is skipped, so a rebuild
    /// of that loop waits until a later live verdict moves the position past the stored rows (or gives up after
    /// Cplm:Backfill:EpisodeRebuildMaxWaitMinutes).</summary>
    public async Task ApplyLiveAsync(string loopId, string windowKind, DateTime windowEnd, Func<Task> apply, CancellationToken ct)
    {
        var gate = Lock(loopId, windowKind);
        await gate.WaitAsync(ct);
        try
        {
            await apply();
            _applied.AddOrUpdate((loopId, windowKind), windowEnd, (_, seen) => windowEnd > seen ? windowEnd : seen);
        }
        finally { gate.Release(); }
    }

    /// <summary>The rebuild of one loop and window kind, holding the gate; <paramref name="work"/> is told the live position.</summary>
    public async Task<T> RebuildAsync<T>(string loopId, string windowKind, Func<LiveEpisodePosition, Task<T>> work, CancellationToken ct)
    {
        var gate = Lock(loopId, windowKind);
        await gate.WaitAsync(ct);
        try { return await work(Position(loopId, windowKind)); }
        finally { gate.Release(); }
    }

    public LiveEpisodePosition Position(string loopId, string windowKind) =>
        new(_applied.TryGetValue((loopId, windowKind), out var end) ? end : null, _started.UtcDateTime, _clock() - _started >= SettleAfter);

    private SemaphoreSlim Lock(string loopId, string windowKind) => _locks.GetOrAdd((loopId, windowKind), _ => new SemaphoreSlim(1, 1));
}
