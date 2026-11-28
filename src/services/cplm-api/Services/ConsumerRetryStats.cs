using System.Collections.Concurrent;

namespace Traverse.CplmApi.Services;

/// <summary>
/// CHG-238 - the database retry state of each CPLM consumer, surfaced by /health (consumers.&lt;name&gt;.database). One
/// singleton for the process; each consumer's <see cref="ConsumerDbRetry"/> writes its own entry.
/// </summary>
public sealed class ConsumerRetryStats
{
    private readonly ConcurrentDictionary<string, ConsumerRetryState> _states = new();

    /// <summary>The entry of one consumer (created on first use).</summary>
    public ConsumerRetryState For(string consumer, Func<DateTimeOffset>? clock = null) =>
        _states.GetOrAdd(consumer, _ => new ConsumerRetryState(clock));

    /// <summary>What /health shows for one consumer; null when that consumer never started.</summary>
    public ConsumerRetrySnapshot? Snapshot(string consumer) => _states.TryGetValue(consumer, out var s) ? s.Snapshot() : null;

    /// <summary>True while any consumer waits for the database (/health reports Degraded).</summary>
    public bool AnyWaiting => _states.Values.Any(s => s.Waiting);
}

/// <summary>One consumer's retry state. Written by its consume loop, read by /health; every member takes the lock.</summary>
public sealed class ConsumerRetryState
{
    public const string WaitingForDatabase = "WAITING_FOR_DATABASE";
    public const string Ok = "OK";
    private readonly object _lock = new();
    private readonly Func<DateTimeOffset> _clock;
    private bool _waiting;
    private int _attempt;
    private DateTimeOffset? _since, _lastErrorUtc, _lastSkippedUtc;
    private string? _lastError, _lastSkipped, _stalledRecord;
    private DateTimeOffset? _stalledSince;
    private long _retried, _skipped;

    public ConsumerRetryState(Func<DateTimeOffset>? clock = null) => _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public bool Waiting { get { lock (_lock) return _waiting; } }
    public int Attempt { get { lock (_lock) return _attempt; } }

    /// <summary>A transient database error: the consumer waits (from now, if it was not waiting) and this is attempt n.
    /// <paramref name="newRecord"/> counts a record that had not failed before.</summary>
    internal int OnTransient(string error, bool newRecord)
    {
        lock (_lock)
        {
            var now = _clock();
            if (!_waiting) { _waiting = true; _since = now; }
            _attempt++;
            if (newRecord) _retried++;
            _lastError = error;
            _lastErrorUtc = now;
            return _attempt;
        }
    }

    /// <summary>Every waiting record is stored or skipped: the database is back. The last error stays on record.</summary>
    internal void OnRecovered()
    {
        lock (_lock)
        {
            _waiting = false;
            _attempt = 0;
            _since = null;
            _stalledRecord = null;
            _stalledSince = null;
        }
    }

    /// <summary>Review M-4: one record has waited past the stall limit (its identity, and since it first waited).</summary>
    internal void OnStalled(string record, DateTimeOffset since)
    {
        lock (_lock)
        {
            _stalledRecord = record;
            _stalledSince = since;
        }
    }

    /// <summary>That record is stored, skipped or no longer held here.</summary>
    internal void ClearStalled(string record)
    {
        lock (_lock)
        {
            if (_stalledRecord != record) return;
            _stalledRecord = null;
            _stalledSince = null;
        }
    }

    /// <summary>A record skipped for good (unusable, or refused by the database permanently), with its identity.</summary>
    internal void OnSkipped(string detail)
    {
        lock (_lock)
        {
            _skipped++;
            _lastSkipped = detail;
            _lastSkippedUtc = _clock();
        }
    }

    public ConsumerRetrySnapshot Snapshot()
    {
        lock (_lock)
            return new ConsumerRetrySnapshot(_waiting ? WaitingForDatabase : Ok, _attempt, _since, _lastError, _lastErrorUtc,
                _retried, _skipped, _lastSkipped, _lastSkippedUtc, _stalledRecord, _stalledSince);
    }
}

/// <summary>/health: state (WAITING_FOR_DATABASE or OK), the attempt of the current wait and since when, the last database
/// error (no secrets), records that needed a retry, records skipped for good and the last one; review M-4: the record that
/// has waited past the stall limit (5 min or 10 attempts) and since when it waits.</summary>
public sealed record ConsumerRetrySnapshot(
    string State, int Attempt, DateTimeOffset? WaitingSinceUtc, string? LastError, DateTimeOffset? LastErrorUtc,
    long RetriedRecords, long SkippedRecords, string? LastSkipped, DateTimeOffset? LastSkippedUtc,
    string? StalledRecord = null, DateTimeOffset? StalledSinceUtc = null);
