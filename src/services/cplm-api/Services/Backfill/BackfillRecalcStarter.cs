namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.4) - plans a backfill's recalculation from the database (loops, persistence history,
/// applied deployments, stored windows) and submits its segments ONE AT A TIME: the run-event consumer submits the first, the
/// monitor the next once the previous job has finished. One bounded job at a time keeps the cluster's free slots for the
/// streaming jobs (each configuration deployment inside the range gives a backfill another segment). Across backfills too
/// (final review B-I1): a backfill LOADED while another one is open waits in BackfillRecalcQueue.
/// CHG-233 (3.4b, 6.2d): every segment is split into chunks of at most Cplm:Backfill:MaxMarkHoursPerJob hours of marks, each chunk
/// into loop batches of at most Cplm:Backfill:MaxLoopsPerJob loops (the batch is folded into the chunk number), one job
/// each, submitted in the same one-at-a-time order (a submission = one (segment, chunk), one analysis run).
/// Planning is deterministic for one LOADED event (it plans as of the event's time), so segment and chunk numbers stay the same.
/// </summary>
public sealed class BackfillRecalcStarter
{
    private readonly IBackfillRecalcStore _store;
    private readonly ICplmRecomputeService _recompute;
    private readonly IBackfillRunEventPublisher _publisher;
    private readonly IReadOnlyList<string> _windowKinds;
    private readonly int _maxMarkHoursPerJob;
    private readonly int _maxLoopsPerJob;
    private readonly bool _evidenceEnabled;
    private readonly ILogger<BackfillRecalcStarter> _logger;
    private readonly BackfillRecalcHealth? _health;

    public BackfillRecalcStarter(IBackfillRecalcStore store, ICplmRecomputeService recompute, IBackfillRunEventPublisher publisher,
        Microsoft.Extensions.Options.IOptions<BackfillRecalcOptions> options, ILogger<BackfillRecalcStarter> logger,
        BackfillRecalcHealth? health = null)
    {
        _health = health;
        _store = store;
        _recompute = recompute;
        _publisher = publisher;
        // the live Fusion job's fuse-window-kinds (Cplm:Backfill:WindowKinds, default 12h,24h): the only kinds a gate result has
        _windowKinds = options.Value.Kinds;
        // 3.4b: the job holds each loop's whole read range in memory - at most this many hours of marks per job
        _maxMarkHoursPerJob = options.Value.MaxMarkHoursPerJob;
        _maxLoopsPerJob = options.Value.MaxLoopsPerJob;   // 6.2d: and at most this many loops (0 or less = no limit)
        _evidenceEnabled = options.Value.EvidenceEnabled;   // CHG-239: false = the jobs emit no evidence
        _logger = logger;
    }

    /// <summary>Plans the recalculation. <paramref name="recordedMaxLoopsPerJob"/> = what an already planned backfill recorded
    /// (BackfillManifestKeys.MaxLoopsPerJob; 0 = none): a replan cuts the same parts whatever the setting is now. Null = a new
    /// backfill: the current Cplm:Backfill:MaxLoopsPerJob.</summary>
    public async Task<BackfillRecalcPlan> PlanAsync(BackfillRunInfo info, CancellationToken ct, int? recordedMaxLoopsPerJob = null,
        bool? recordedEvidenceEnabled = null, IReadOnlyDictionary<int, IReadOnlyList<IReadOnlyList<string>>>? recordedBatches = null,
        bool legacyBatching = false, bool sendGap = true)
    {
        var maxLoops = recordedMaxLoopsPerJob ?? _maxLoopsPerJob;
        var evidence = recordedEvidenceEnabled ?? _evidenceEnabled;   // CHG-239: a replan keeps the first part's state
        var requested = info.LoopIds.Distinct(StringComparer.Ordinal).ToList();
        var loops = requested.Count == 0 ? Array.Empty<BackfillLoop>() : await _store.LoopsAsync(requested, ct);
        if (loops.Count < requested.Count)
            _logger.LogWarning("Backfill {Backfill}: {Missing} of {Requested} loop(s) are not registered and are not recalculated: {Loops}",
                info.BackfillId, requested.Count - loops.Count, requested.Count,
                string.Join(", ", requested.Except(loops.Select(l => l.LoopId), StringComparer.Ordinal).Take(20)));
        var ids = loops.Select(l => l.LoopId).ToList();
        var p = ids.Count == 0 ? 0 : await _store.PersistenceWindowsAsync(ids, ct);
        var window = BackfillRecalcPlanner.Window(info.FromMs, info.ToMs, info.PlanAtMs, p);
        // 6.2g: linked loops share a job. A backfill the old release planned keeps its sorted cut (legacyBatching); one planned
        // by this release reads its recorded batches back, so changed links never move a loop to another part
        var links = !legacyBatching && recordedBatches is null && ids.Count > 0 && !window.HistorianOnly && !window.Empty
            ? await _store.LinksAsync(ids, ct) : BackfillLoopLinks.None;
        var batching = legacyBatching ? null
            : new BackfillBatchingInput(links, recordedBatches, msg => _logger.LogWarning("Backfill {Backfill}: {Message}", info.BackfillId, msg));
        if (window.HistorianOnly || window.Empty || ids.Count == 0)
            return BackfillRecalcPlanner.Plan(info, loops, p, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(), _windowKinds,
                _maxMarkHoursPerJob, maxLoops, evidence, batching, sendGap);
        var bundles = await _store.BundlesAsync(loops.Select(l => l.Site).Distinct(StringComparer.Ordinal).ToList(), window.LastMarkMs, ct);
        var stored = await _store.StoredWindowsAsync(ids, _windowKinds, window.FirstMarkMs, window.LastMarkMs, ct);
        var plan = BackfillRecalcPlanner.Plan(info, loops, p, bundles, stored, _windowKinds, _maxMarkHoursPerJob, maxLoops, evidence, batching, sendGap);
        if (links.Pairs.Count > 0)
            _logger.LogInformation("Backfill {Backfill}: {Loops} loop(s) in {Components} linked group(s) cut into {Batches} batch(es) over {Segments} segment(s), at most {Max} loop(s) per job",
                info.BackfillId, ids.Count, BackfillLoopBatching.Components(loops, links).Count,
                plan.BatchesBySegment?.Values.Sum(v => v.Count) ?? 0, plan.BatchesBySegment?.Count ?? 0, maxLoops);
        return plan;
    }

    /// <summary>Submits the first (segment, chunk) with work that has no run yet; null when none is left. A refused submission
    /// throws InvalidOperationException (the run is then marked SUBMIT_FAILED by the core path).</summary>
    public async Task<CplmRecomputeHandle?> SubmitNextAsync(BackfillRecalcPlan plan, IReadOnlySet<(int Segment, int Chunk)> registered,
        CancellationToken ct)
    {
        var position = -1;
        for (var i = 0; i < plan.Segments.Count && position < 0; i++)
            if (plan.Segments[i].HasWork && !registered.Contains(plan.Segments[i].Part)) position = i;
        if (position < 0) return null;
        var next = plan.Segments[position];
        if (registered.Count == 0)
            _logger.LogInformation("Backfill {Backfill}: recalculation evidence is {Evidence} (Cplm:Backfill:EvidenceEnabled as recorded on the plan)",
                plan.Info.BackfillId, plan.EvidenceEnabled ? "ON" : "OFF (--evidence-emit none)");
        var handle = (await _recompute.StartBackfillRecalcAsync(plan with { Segments = new[] { next } }, ct)).FirstOrDefault();
        _health?.OnSubmitted(plan.Info.BackfillId, position + 1, plan.Segments.Count);   // /health: chunk n of m
        _logger.LogInformation(
            "Backfill {Backfill}: recalculation part {Part} of {Parts} submitted (segment {Segment}, chunk {Chunk}) - {Loops} loop(s), marks {First:o} .. {Last:o}, read from {ReadFrom:o}, {Targets} window(s), bundle {Bundle}, job {Job}",
            plan.Info.BackfillId, position + 1, plan.Segments.Count, next.Index, next.Chunk, next.Loops.Count,
            DateTimeOffset.FromUnixTimeMilliseconds(next.FirstMarkMs), DateTimeOffset.FromUnixTimeMilliseconds(next.LastMarkMs),
            DateTimeOffset.FromUnixTimeMilliseconds(next.ReadFromMs),
            next.Targets is null ? "every" : next.TargetCount.ToString(), next.BundleHash ?? "none", handle?.JobId);
        return handle;
    }

    /// <summary>cplm-api's run event (origin cplm-api). The counts go on DONE only.</summary>
    public async Task PublishAsync(BackfillRunInfo info, string state, DateTimeOffset at, CancellationToken ct,
        long? resultsUpdated = null, long? daysUpdated = null, string? error = null)
    {
        var evt = info.Event(state, at) with { ResultsUpdated = resultsUpdated, DaysUpdated = daysUpdated, Error = error };
        await _publisher.PublishAsync(evt, ct);
        if (state is BackfillRunEvent.Done or BackfillRunEvent.Failed) _health?.OnFinished(evt);   // /health: the last finished
    }
}
