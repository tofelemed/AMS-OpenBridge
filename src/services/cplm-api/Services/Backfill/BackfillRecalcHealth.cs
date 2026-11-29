namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-233 (Task 6.1f) - the recalculation part of GET /health (<c>backfill.recalculation</c>; this class builds that object), so an operator sees what the
/// backfill recalculation is doing without the database or the logs.
/// <list type="bullet">
/// <item>In-process state (never a query): the part n of m the starter last submitted, the last finished backfill (the DONE /
/// FAILED event the starter published), the monitor's last pass and last error.</item>
/// <item>ONE cheap query otherwise - the open runs (<see cref="IBackfillRecalcStore.OpenRunsAsync"/>), for the active and the
/// queued backfills: 2 s timeout, cached for 15 s, failures included (a /health poll never hammers a sick database).</item>
/// <item>A failed query drops only its fields (active, queued: null) and sets <c>error</c> to the exception TYPE name only -
/// no message, so no connection string or password can leak. <c>DatabaseUnavailable</c> when the caller already knows the
/// database is down (the 503 answer): no query is made. The HTTP status logic is not touched.</item>
/// </list>
/// </summary>
public sealed class BackfillRecalcHealth
{
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);

    private readonly IBackfillRecalcStore _store;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Microsoft.Extensions.Options.IOptions<BackfillRecalcOptions>? _options;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _query = new(1, 1);
    private readonly Dictionary<Guid, (int Part, int Parts)> _parts = new();
    private BackfillRunEvent? _lastFinished;
    private DateTimeOffset? _lastPass, _lastErrorAt;
    private string? _lastError;
    private (DateTimeOffset At, IReadOnlyList<BackfillRunRow>? Open, string? Error)? _cache;

    public BackfillRecalcHealth(IBackfillRecalcStore store, Func<DateTimeOffset>? clock = null, TimeSpan? queryTimeout = null,
        Microsoft.Extensions.Options.IOptions<BackfillRecalcOptions>? options = null)
    {
        _options = options;
        _store = store;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _timeout = queryTimeout ?? QueryTimeout;
    }

    /// <summary>The starter submitted part <paramref name="part"/> of <paramref name="parts"/> of the backfill's plan.</summary>
    public void OnSubmitted(Guid backfillId, int part, int parts) { lock (_gate) _parts[backfillId] = (part, parts); }

    /// <summary>The starter published DONE or FAILED.</summary>
    public void OnFinished(BackfillRunEvent evt)
    {
        lock (_gate) { _parts.Remove(evt.BackfillId); _lastFinished = evt; }
    }

    /// <summary>The monitor completed a pass.</summary>
    public void OnPass(DateTimeOffset at) { lock (_gate) _lastPass = at; }

    /// <summary>A monitor step failed: the exception type only.</summary>
    public void OnError(Exception ex)
    {
        lock (_gate) { _lastError = ex.GetType().Name; _lastErrorAt = _clock(); }
    }

    /// <param name="queryDatabase">false when the database is known to be down: only in-process state is shown.</param>
    public async Task<object> SnapshotAsync(bool queryDatabase, CancellationToken ct)
    {
        IReadOnlyList<BackfillRunRow>? open = null;
        string? error = null;
        if (!queryDatabase) error = "DatabaseUnavailable";
        else (open, error) = await OpenRunsCachedAsync(ct);

        lock (_gate)
        {
            var groups = open is null ? null : BackfillRecalcQueue.Active(open);
            var markers = open?.Where(r => r.QueueMarker && r.State == BackfillRecalcQueue.QueuedState
                                           && !groups!.Any(g => g[0].Info.BackfillId == r.Info.BackfillId)).ToList();
            var oldest = markers?.OrderBy(m => m.Info.PlanAtMs).ThenBy(m => m.CreatedAt).FirstOrDefault();
            var last = _lastFinished;
            return new
            {
                // CHG-239: the current evidence switch (a part keeps what it was planned with: its manifest evidence_enabled)
                settings = new { evidenceEnabled = _options?.Value.EvidenceEnabled ?? true },
                active = groups is { Count: > 0 } ? Active(groups[0]) : null,
                queued = markers is null ? null : new
                {
                    count = markers.Count, oldestBackfillId = oldest?.Info.BackfillId, oldestQueuedAtUtc = oldest?.CreatedAt
                },
                lastFinished = last is null ? null : new
                {
                    backfillId = last.BackfillId, state = last.State, error = last.Error, finishedAtUtc = last.At,
                    resultsUpdated = last.ResultsUpdated, daysUpdated = last.DaysUpdated
                },
                monitor = new { lastPassUtc = _lastPass, lastError = _lastError, lastErrorUtc = _lastErrorAt },
                error
            };
        }
    }

    /// <summary>The active backfill: the run being followed is the first not finished (else the last).</summary>
    private object Active(List<BackfillRunRow> runs)
    {
        var current = runs.FirstOrDefault(r => !r.Terminal) ?? runs[^1];
        var id = current.Info.BackfillId;
        var known = _parts.TryGetValue(id, out var p);
        return new
        {
            backfillId = id, analysisRunIds = runs.Select(r => r.AnalysisRunId).ToList(), state = current.State,
            flinkJobId = current.FlinkJobId,
            // the run's own state (analysis_run.state) as the monitor last stored it - not a live Flink call
            runState = current.State,
            submittedAtUtc = current.CreatedAt,
            // part n of m: from the plan the starter submitted (after a restart: the runs found, m unknown until the next submit)
            // CHG-233 (6.2d): a part = a (segment, time chunk, loop batch) job; chunk / ofChunks stay for old readers (d10_monitor), same values
            part = known ? p.Part : runs.Count, ofParts = known ? p.Parts : (int?)null,
            chunk = known ? p.Part : runs.Count, ofChunks = known ? p.Parts : (int?)null
        };
    }

    private async Task<(IReadOnlyList<BackfillRunRow>? Open, string? Error)> OpenRunsCachedAsync(CancellationToken ct)
    {
        await _query.WaitAsync(ct);
        try
        {
            if (_cache is { } c && _clock() - c.At < CacheFor) return (c.Open, c.Error);
            IReadOnlyList<BackfillRunRow>? open = null;
            string? error = null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);
            try { open = await _store.OpenRunsAsync(cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { error = nameof(TimeoutException); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { error = ex.GetType().Name; }
            _cache = (_clock(), open, error);
            return (open, error);
        }
        finally { _query.Release(); }
    }
}
