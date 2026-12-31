using System.Collections.Concurrent;
using Traverse.IngestionService.Models;

namespace Traverse.IngestionService.Pipeline;

/// <summary>What the subscriber measures when the feed state is taken.</summary>
public sealed record FeedInputs(int QueueDepth, int QueueCapacity, long? OldestUnsentMs, bool Connected, string? ConnectionError);

/// <summary>The state of one live feed. Lag may be negative: then the source's clock is ahead of ours.</summary>
public sealed record FeedState(
    bool Degraded, IReadOnlyList<string> Reasons, long? DegradedSinceMs,
    long? LagP95Ms, long? LagMaxMs, long OldestUnsentSeconds, int QueueDepth, int QueueCapacity, long SecondsSinceMessage,
    int StallSeconds)
{
    public object ToPayload() => new
    {
        status = Degraded ? "Degraded" : "Running",
        reasons = Reasons,
        degradedSince = DegradedSinceMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null,
        lagP95Seconds = LagP95Ms / 1000.0,
        lagMaxSeconds = LagMaxMs / 1000.0,
        oldestUnsentSeconds = OldestUnsentSeconds,
        queueDepth = QueueDepth,
        queueCapacity = QueueCapacity,
        secondsSinceMessage = SecondsSinceMessage,
    };
}

/// <summary>
/// CHG-454 Change 3: is the live feed late or stopped? Four signs, any one is enough:
/// the data is late when it arrives (per loop: our time minus source time of its newest value in the last minute, 95 % of
/// the loops within the limit, and never one loop alone); samples wait too long for Kafka; the message queue stays nearly full (works without
/// trusting the source's clock); or nothing arrives at all.
/// A loop whose values do not change is not late: only messages are measured, never the age of the last sample.
/// </summary>
public sealed class FeedHealth
{
    private const long WindowMs = 60_000, SustainMs = 10_000, ClearMs = 60_000;
    private const double QueueShare = 0.8;

    private readonly IngestionOptions _options;
    private readonly ConcurrentDictionary<string, (long LagMs, long AtMs)> _lagByLoop = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _heardByLoop = new(StringComparer.OrdinalIgnoreCase);
    private readonly long _startedMs;
    private long _lastMessageMs;
    private long? _lateSince, _queueSince, _degradedSince;
    private long _lastFaultMs;
    private IReadOnlyList<string> _reasons = Array.Empty<string>();

    public FeedHealth(IngestionOptions options, long startedMs)
    {
        _options = options;
        _startedMs = _lastMessageMs = startedMs;
    }

    /// <summary>Any message at all, registered or not.</summary>
    public void OnMessage(long nowMs) => Interlocked.Exchange(ref _lastMessageMs, nowMs);

    /// <summary>Any message of a registered loop, also a repeat or a late one.</summary>
    public void OnLoopMessage(string loopId, long nowMs) => _heardByLoop[loopId] = nowMs;

    /// <summary>Since the loop's last message, or since the start when it has sent none.</summary>
    public long SecondsWithoutMessage(string loopId, long nowMs) =>
        Math.Max(0, (nowMs - (_heardByLoop.TryGetValue(loopId, out var at) ? at : _startedMs)) / 1000);

    /// <summary>A live value that is newer than the one the loop held for that signal. Repeats of an unchanged value keep
    /// their old source time and say nothing about lag, so the caller leaves them out.</summary>
    public void OnAdvance(string loopId, long lagMs, long nowMs) => _lagByLoop[loopId] = (lagMs, nowMs);

    public long? LagOf(string loopId) => _lagByLoop.TryGetValue(loopId, out var l) ? l.LagMs : null;

    /// <summary>Called once a second by one task.</summary>
    public FeedState Evaluate(long nowMs, FeedInputs x)
    {
        var lags = _lagByLoop.Values.Where(l => nowMs - l.AtMs < WindowMs).Select(l => l.LagMs).Order().ToArray();
        // Never the worst loop alone: with fewer than 20 loops one wrong clock would be the 95 % value.
        long? p95 = lags.Length == 0 ? null : lags[Math.Max(0, Math.Min((int)Math.Ceiling(0.95 * lags.Length) - 1, lags.Length - 2))];
        long? max = lags.Length == 0 ? null : lags[^1];
        var unsentSeconds = x.OldestUnsentMs is { } made ? Math.Max(0, (nowMs - made) / 1000) : 0;
        var silentSeconds = Math.Max(0, (nowMs - Interlocked.Read(ref _lastMessageMs)) / 1000);

        var faults = new List<string>();
        if (Lasting(ref _lateSince, p95 > _options.LagWarnSeconds * 1000L, nowMs))
            faults.Add($"data arrives {p95 / 1000} s late (worst loop {max / 1000} s)");
        if (unsentSeconds > _options.LagWarnSeconds)
            faults.Add($"samples have waited {unsentSeconds} s for Kafka");
        if (Lasting(ref _queueSince, x.QueueDepth >= QueueShare * x.QueueCapacity, nowMs))
            faults.Add($"message queue nearly full ({x.QueueDepth} of {x.QueueCapacity})");
        if (silentSeconds >= _options.StallSeconds)
            faults.Add($"no message for {silentSeconds} s ({(x.Connected ? "connected" : "not connected: " + (x.ConnectionError ?? "reconnecting"))})");

        if (faults.Count > 0)
        {
            _degradedSince ??= nowMs;
            _lastFaultMs = nowMs;
            _reasons = faults;
        }
        else if (_degradedSince is not null && nowMs - _lastFaultMs >= ClearMs)
        {
            _degradedSince = null;
            _reasons = Array.Empty<string>();
        }
        return new FeedState(_degradedSince is not null, _reasons, _degradedSince, p95, max, unsentSeconds,
            x.QueueDepth, x.QueueCapacity, silentSeconds, _options.StallSeconds);
    }

    private static bool Lasting(ref long? since, bool now, long nowMs)
    {
        if (!now) { since = null; return false; }
        since ??= nowMs;
        return nowMs - since >= SustainMs;
    }
}
