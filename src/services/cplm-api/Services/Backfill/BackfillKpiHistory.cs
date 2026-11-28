using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>Queues the IoTDB KPI history point of a recalculated result cplm-api has just stored as the official row.</summary>
public interface IBackfillKpiHistory
{
    /// <summary>Never blocks on IoTDB and never throws: a point the queue cannot take is counted failed (/health).</summary>
    void Enqueue(JsonElement root, string loopId);
}

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.5) - KPI history from the recalculated rows. KpiHistoryConsumerService reads the
/// gate-results topic in its own group, BEFORE cplm-api has decided whether a recalculated (purpose BACKFILL) result is
/// stored, so it keeps refusing those; BackfillGateWriter queues the point here right after it has inserted or replaced the
/// row (BackfillGateRule.Stored). The point is the live one's device and fields at the window end
/// (KpiHistoryMapper.MapRecalculated), so the earlier value at that timestamp is overwritten. A field the recalculated
/// result does not carry keeps its earlier value (IoTDB cannot clear one field without a delete).
/// Fix round 1 (ruling I2): this background writer takes the points in order from a bounded queue (<see cref="QueueBound"/>).
///   - Each point gets ONE attempt: Ok -> written; Rejected or unavailable -> counted failed, not retried (the stored row is
///     right; only its IoTDB copy, read once Postgres no longer holds the window, keeps the earlier value).
///   - <see cref="PauseAfterFailures"/> consecutive unavailable attempts (transport, HTTP error, timeout) pause writing for
///     <see cref="Pause"/>; the points arriving meanwhile wait in the queue and are written after it. A success or a
///     rejection (IoTDB answered) resets the count.
///   - A point that finds the queue full is counted failed; the points still queued when cplm-api stops are counted failed.
/// The result consumer never waits for IoTDB. One reader (this loop) and one writer (the result consumer).
/// </summary>
public sealed class BackfillKpiHistory : BackgroundService, IBackfillKpiHistory
{
    public const int QueueBound = 10_000;
    public const int PauseAfterFailures = 5;
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(1);
    private readonly IotDbWriteClient _iotdb;
    private readonly IotDbWriteOptions _opts;
    private readonly BackfillGateStats _stats;
    private readonly ILogger _logger;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly int _capacity;
    private readonly Channel<KpiHistoryPoint> _queue;
    private int _consecutive;
    private DateTimeOffset _lastLog = DateTimeOffset.MinValue;

    public BackfillKpiHistory(IotDbWriteClient iotdb, IOptions<IotDbWriteOptions> opts, BackfillGateStats stats, ILogger<BackfillKpiHistory> logger)
        : this(iotdb, opts, stats, logger, null, QueueBound) { }

    internal BackfillKpiHistory(IotDbWriteClient iotdb, IOptions<IotDbWriteOptions> opts, BackfillGateStats stats, ILogger logger,
        Func<DateTimeOffset>? utcNow, int capacity)
    {
        _iotdb = iotdb;
        _opts = opts.Value;
        _stats = stats;
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _capacity = Math.Max(1, capacity);
        _queue = Channel.CreateBounded<KpiHistoryPoint>(new BoundedChannelOptions(_capacity)
        {
            FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = true,   // Wait: TryWrite says "full"
        });
    }

    /// <summary>Points waiting to be written (/health).</summary>
    public int Queued => _queue.Reader.Count;

    /// <summary>Writing resumes at this time (MinValue = never paused).</summary>
    public DateTimeOffset PausedUntil { get; private set; } = DateTimeOffset.MinValue;

    public void Enqueue(JsonElement root, string loopId)
    {
        if (!_iotdb.Enabled) return;
        var point = KpiHistoryMapper.MapRecalculated(root, _opts, out var reason);
        if (point is null)
        {
            _logger.LogDebug("KPI history of the recalculated result of {Loop} not written: {Reason}", loopId, reason);
            return;
        }
        if (!_queue.Writer.TryWrite(point)) Failed(point, $"the queue of {_capacity} points is full");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_iotdb.Enabled) return;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var wait = PausedUntil - _utcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stoppingToken);
                else if (!await _queue.Reader.WaitToReadAsync(stoppingToken)) break;
                await DrainAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        var left = AbandonQueued("cplm-api stopped before IoTDB took it");
        if (left > 0) _logger.LogWarning("KPI history: {Left} recalculated point(s) still queued at shutdown were not written", left);
    }

    /// <summary>Writes the queued points in order until the queue is empty or a pause starts (the loop above; tests call it).</summary>
    internal async Task DrainAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _utcNow() >= PausedUntil && _queue.Reader.TryRead(out var point))
            await WriteOneAsync(point, ct);
    }

    /// <summary>Counts every queued point failed (shutdown); returns how many.</summary>
    internal int AbandonQueued(string why)
    {
        var n = 0;
        while (_queue.Reader.TryRead(out var point)) { Failed(point, why); n++; }
        return n;
    }

    private async Task WriteOneAsync(KpiHistoryPoint point, CancellationToken ct)
    {
        IotDbWriteOutcome outcome;
        var why = "IoTDB unavailable";
        try
        {
            if (point.LegacyTypes is not null) await _iotdb.EnsureTimeseriesAsync(point.Device, point.LegacyTypes, ct);
            outcome = await _iotdb.InsertRowAsync(point.Device, point.TimestampMs, point.Fields, ct);
        }
        catch (Exception ex)   // shutdown included: the row is stored; only this point is lost
        {
            outcome = IotDbWriteOutcome.Unavailable;
            why = $"{ex.GetType().Name}: {ex.Message}";
        }
        if (outcome == IotDbWriteOutcome.Ok) { _consecutive = 0; _stats.OnHistoryWritten(); return; }
        if (outcome == IotDbWriteOutcome.Rejected) { _consecutive = 0; Failed(point, "rejected by IoTDB"); return; }
        Failed(point, why);
        if (++_consecutive < PauseAfterFailures) return;
        _consecutive = 0;
        PausedUntil = _utcNow() + Pause;
        _logger.LogWarning("KPI history: IoTDB failed {Failures} times in a row; writing pauses until {Until:o} ({Queued} point(s) wait in the queue)",
            PauseAfterFailures, PausedUntil, Queued);
    }

    private void Failed(KpiHistoryPoint point, string why)
    {
        var detail = $"{point.Device} @ {DateTimeOffset.FromUnixTimeMilliseconds(point.TimestampMs):o}: {why}";
        _stats.OnHistoryFailed(detail);
        var now = _utcNow();
        if (now - _lastLog < LogEvery) return;
        _lastLog = now;
        _logger.LogWarning("KPI history of a recalculated result NOT written to IoTDB (not retried; the stored result is right, IoTDB keeps the earlier point): {Detail}; {Failed} point(s) so far",
            detail, _stats.HistoryFailed);
    }
}
