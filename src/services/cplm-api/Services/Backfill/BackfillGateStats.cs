using System.Collections.Concurrent;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-233 - recalculated gate results (purpose BACKFILL) this process handled, surfaced by /health
/// (consumers.results.backfill), in the KpiHistoryStats pattern. <c>Failed</c> rows were refused by the database for good
/// (a permanent error) and NOT stored: a non-zero count means a recalculation run must be repeated. CHG-238: a transient
/// database error is not counted here - the result consumer seeks back and retries the row (consumers.results.database).
/// Final-review fixes: <c>Unchanged</c> (B-I2: the stored row already said the same, nothing written),
/// <c>KeptAssumedQuality</c> (C-I3: judged on assumed historian quality, the stored row stays; CHG-242: unless the new row
/// holds more samples and Cplm:Backfill:AssumedQualityMayReplace is on) and <c>DroppedNoRun</c> (minor a: no analysis_run_id,
/// never stored). CHG-242: kept rows are also tallied per run, for the backfill's DONE note (in memory: a restart between the
/// rows and DONE loses the note, never a result).
/// </summary>
public sealed class BackfillGateStats
{
    private long _inserted, _replaced, _skipped, _failed, _unchanged, _keptAssumedQuality, _droppedNoRun;
    public long Inserted => Interlocked.Read(ref _inserted);
    public long Replaced => Interlocked.Read(ref _replaced);
    public long Skipped => Interlocked.Read(ref _skipped);
    public long Failed => Interlocked.Read(ref _failed);
    public long Unchanged => Interlocked.Read(ref _unchanged);
    public long KeptAssumedQuality => Interlocked.Read(ref _keptAssumedQuality);
    public long DroppedNoRun => Interlocked.Read(ref _droppedNoRun);
    public Guid? LastRunId { get; private set; }
    public DateTimeOffset? LastFailureUtc { get; private set; }
    /// <summary>The last failed row and its error, one line.</summary>
    public string? LastFailure { get; private set; }

    public void On(BackfillGateAction action, Guid? runId)
    {
        if (runId is not null) LastRunId = runId;
        switch (action)
        {
            case BackfillGateAction.Insert: Interlocked.Increment(ref _inserted); break;
            case BackfillGateAction.Replace: Interlocked.Increment(ref _replaced); break;
            case BackfillGateAction.Skip: Interlocked.Increment(ref _skipped); break;
            case BackfillGateAction.Failed: Interlocked.Increment(ref _failed); break;
            case BackfillGateAction.Unchanged: Interlocked.Increment(ref _unchanged); break;
            case BackfillGateAction.KeptAssumedQuality:
                Interlocked.Increment(ref _keptAssumedQuality);
                if (runId is { } id) CountKept(id);
                break;
            case BackfillGateAction.DroppedNoRun: Interlocked.Increment(ref _droppedNoRun); break;
        }
    }

    // CHG-242: rows kept for assumed quality, per analysis run; the monitor reads them for DONE and forgets them once the
    // backfill is closed. The cap only bounds runs never closed by this process (a redelivery after DONE): a note, no result.
    // Accepted limits (review M-5, notes only): the count is of messages, not distinct windows - a kept row read again (a
    // seek back after a retry, a rebalance replay) is counted again, so the note can over-count; reaching the cap clears
    // every tally, so an open backfill's note can under-count or vanish; a restart loses the tallies. The note is a hint
    // for the panel; the stored results and the /health totals are never affected.
    private const int KeptRunsLimit = 1024;
    private readonly ConcurrentDictionary<Guid, long> _keptByRun = new();

    private void CountKept(Guid runId)
    {
        if (!_keptByRun.ContainsKey(runId) && _keptByRun.Count >= KeptRunsLimit) _keptByRun.Clear();
        _keptByRun.AddOrUpdate(runId, 1, (_, n) => n + 1);
    }

    /// <summary>CHG-242: the rows of these runs (a backfill's parts) kept for assumed quality.</summary>
    public long KeptAssumedQualityOf(IEnumerable<Guid> runIds) =>
        runIds.Distinct().Sum(id => _keptByRun.TryGetValue(id, out var n) ? n : 0);

    /// <summary>CHG-242: the backfill is closed - its runs' tallies are no longer needed (the /health totals stay).</summary>
    public void ForgetRuns(IEnumerable<Guid> runIds)
    {
        foreach (var id in runIds) _keptByRun.TryRemove(id, out _);
    }

    public void OnFailed(Guid? runId, string detail)
    {
        On(BackfillGateAction.Failed, runId);
        LastFailureUtc = DateTimeOffset.UtcNow;
        LastFailure = detail;
    }

    // CHG-233 (Task 3.5): the IoTDB KPI history points of stored rows (BackfillKpiHistory). A failed point is not retried: the
    // stored row is right, only its IoTDB copy (read once Postgres no longer holds the window) keeps the earlier value.
    private long _historyWritten, _historyFailed;
    public long HistoryWritten => Interlocked.Read(ref _historyWritten);
    public long HistoryFailed => Interlocked.Read(ref _historyFailed);
    public DateTimeOffset? LastHistoryFailureUtc { get; private set; }
    public string? LastHistoryFailure { get; private set; }

    public void OnHistoryWritten() => Interlocked.Increment(ref _historyWritten);

    public void OnHistoryFailed(string detail)
    {
        Interlocked.Increment(ref _historyFailed);
        LastHistoryFailureUtc = DateTimeOffset.UtcNow;
        LastHistoryFailure = detail;
    }
}
