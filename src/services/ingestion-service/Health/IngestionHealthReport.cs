namespace Traverse.IngestionService.Health;

/// <summary>
/// CHG-228 / CHG-236 Task 6.1e: assembles the backfill, lateRouting and gaps parts of /health. Values from the live
/// objects are read on every call (cheap, in memory). The one database read is cached for 15 s (a failure too, so a
/// dead database is not hammered), runs with a short timeout, and when it fails the parts keep everything that does not
/// need it and gain an "error" field. <see cref="BuildAsync"/> never throws (unless the caller cancels), so /health always
/// answers. The error names the failure by type only: a driver message can carry a host name or a connection detail.
/// </summary>
public sealed class IngestionHealthReport
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    private readonly IHealthLive _live;
    private readonly IHealthDbReader _db;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset? _cachedAt;
    private HealthDbRead? _cached;
    private string? _cachedError;

    public IngestionHealthReport(IHealthLive live, IHealthDbReader db, Func<DateTimeOffset>? now = null, TimeSpan? timeout = null)
    {
        _live = live;
        _db = db;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<IngestionHealthParts> BuildAsync(CancellationToken ct)
    {
        var (db, dbError) = await ReadDbCachedAsync(ct);

        var backfill = new Dictionary<string, object?>();
        var late = new Dictionary<string, object?>();
        var gaps = new Dictionary<string, object?>();
        string? backfillError = null;
        try
        {
            backfill["activeRun"] = _live.ActiveRun();
            backfill["otReaderRetries"] = _live.OtRetries();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { backfillError = HealthText.Describe(ex); }
        try
        {
            var l = _live.Late();
            late["enabled"] = l.Enabled;
            late["openRuns"] = l.OpenRuns;
            late["oldestOpenedAt"] = l.OldestOpenedAt;
            late["bufferedSamples"] = l.BufferedSamples;
            late["outcomes"] = l.Outcomes;
            late["maxBufferedPerLoop"] = l.MaxBufferedPerLoop;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { late["error"] = HealthText.Describe(ex); }
        string? gapsError = null;
        try
        {
            var g = _live.Gaps();
            gaps["detectorEnabled"] = g.DetectorEnabled;
            gaps["autoBackfillEnabled"] = g.AutoBackfillEnabled;
            gaps["schedulerLastPassAt"] = g.SchedulerLastPassAt;
            gaps["schedulerLastError"] = g.SchedulerLastError;
            gaps["reconcilerLastRunAt"] = g.ReconcilerLastRunAt;
            gaps["reconcilerLastResult"] = g.ReconcilerLastResult;
            gaps["sourceWide"] = g.SourceWide ?? Array.Empty<Backfill.Gaps.SourceWideStatus>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { gapsError = HealthText.Describe(ex); }

        if (db is not null)
        {
            backfill["queuedRuns"] = db.Queued;
            backfill["lastFinishedRun"] = db.LastRun;
            gaps["byState"] = db.GapsByState;
        }
        var error = backfillError ?? dbError;
        if (error is not null) backfill["error"] = error;
        error = gapsError ?? dbError;
        if (error is not null) gaps["error"] = error;
        return new IngestionHealthParts(backfill, late, gaps);
    }

    private async Task<(HealthDbRead? Db, string? Error)> ReadDbCachedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cachedAt is { } at && _now() - at < CacheFor) return (_cached, _cachedError);
            (_cached, _cachedError) = await ReadDbAsync(ct);
            _cachedAt = _now();
            return (_cached, _cachedError);
        }
        finally { _gate.Release(); }
    }

    private async Task<(HealthDbRead? Db, string? Error)> ReadDbAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            var read = _db.ReadAsync(timeout.Token);
            // A reader that ignores its token must not hold /health: stop waiting at the timeout.
            var finished = await Task.WhenAny(read, Task.Delay(_timeout, ct));
            if (finished != read)
            {
                ct.ThrowIfCancellationRequested();
                _ = read.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);   // observe a late failure
                return (null, $"database read timed out after {_timeout.TotalSeconds:0.#} s");
            }
            return (await read, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return (null, $"database read timed out after {_timeout.TotalSeconds:0.#} s"); }
        catch (Exception ex) { return (null, $"database read failed ({ex.GetType().Name})"); }
    }
}
