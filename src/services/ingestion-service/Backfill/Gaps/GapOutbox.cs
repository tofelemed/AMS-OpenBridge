namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>
/// CHG-236: the detector's writes waiting for the register. Adding is memory only (the live message path and the 1 s grid
/// sweep never wait on Postgres); the subscriber's 10 s flush loop and its stop write them, all waiting changes in one
/// transaction. A failed write keeps every change, in order, for the next flush, and is logged at most once a minute
/// (the subscriber's flush loop does not look at the result).
/// </summary>
public sealed class GapOutbox
{
    /// <summary>Beyond this many waiting changes (Postgres down for very long) the oldest are dropped and logged.</summary>
    public const int MaxPending = 10_000;
    private const long FailureLogEveryMs = 60_000;

    private readonly IDataGapStore _store;
    private readonly ILogger _log;
    private readonly string _source;
    private readonly object _gate = new();
    private readonly Func<long> _clock;
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private List<GapChange> _pending = new();
    // Null = never logged (a long.MinValue start overflowed "now - last" and silenced the warning: review Important 2).
    private long? _lastFailureLogMs;
    private long? _lastDropLogMs;
    private long _droppedSinceLog;

    /// <param name="clock">Wall clock in Unix ms, for the once-a-minute log limit.</param>
    public GapOutbox(IDataGapStore store, ILogger log, string source, Func<long> clock)
    {
        _store = store;
        _log = log;
        _source = source;
        _clock = clock;
    }

    public int Count { get { lock (_gate) return _pending.Count; } }

    public void Add(GapChange change)
    {
        lock (_gate)
        {
            _pending.Add(change);
            Trim();
        }
    }

    /// <summary>Writes every waiting change in one transaction. True when nothing is left waiting; false when the store
    /// failed (everything is kept, in order, and the next flush tries again).</summary>
    public async Task<bool> FlushAsync(CancellationToken ct)
    {
        await _flushLock.WaitAsync(ct);
        try
        {
            List<GapChange> batch;
            lock (_gate)
            {
                if (_pending.Count == 0) return true;
                batch = _pending;
                _pending = new List<GapChange>();
            }
            try
            {
                await _store.ApplyAsync(batch, ct);
                return true;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    batch.AddRange(_pending);
                    _pending = batch;
                    Trim();
                }
                if (Due(ref _lastFailureLogMs))
                    _log.LogWarning("[{Source}] data-gap register write failed ({Count} change(s) kept for the next try): {Message}",
                        _source, batch.Count, ex.Message);
                return false;
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private void Trim()
    {
        if (_pending.Count <= MaxPending) return;
        var drop = _pending.Count - MaxPending;
        _pending.RemoveRange(0, drop);
        _droppedSinceLog += drop;
        if (!Due(ref _lastDropLogMs)) return;
        _log.LogError("[{Source}] data-gap register unreachable: {Drop} oldest change(s) dropped (more than {Max} waiting)",
            _source, _droppedSinceLog, MaxPending);
        _droppedSinceLog = 0;
    }

    /// <summary>True (and the stamp moved) when the last such log line is a minute old or there was none.</summary>
    private bool Due(ref long? lastMs)
    {
        var now = _clock();
        if (lastMs is { } last && now - last < FailureLogEveryMs) return false;
        lastMs = now;
        return true;
    }
}
