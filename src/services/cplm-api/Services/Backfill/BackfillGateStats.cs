namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-233 - recalculated gate results (purpose BACKFILL) this process handled, surfaced by /health
/// (consumers.results.backfill), in the KpiHistoryStats pattern. <c>Failed</c> rows were refused by the database for good
/// (a permanent error) and NOT stored: a non-zero count means a recalculation run must be repeated. CHG-238: a transient
/// database error is not counted here - the result consumer seeks back and retries the row (consumers.results.database).
/// Final-review fixes: <c>Unchanged</c> (B-I2: the stored row already said the same, nothing written),
/// <c>KeptAssumedQuality</c> (C-I3: judged on assumed historian quality, a stored row is never replaced) and
/// <c>DroppedNoRun</c> (minor a: no analysis_run_id, never stored).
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
            case BackfillGateAction.KeptAssumedQuality: Interlocked.Increment(ref _keptAssumedQuality); break;
            case BackfillGateAction.DroppedNoRun: Interlocked.Increment(ref _droppedNoRun); break;
        }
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
