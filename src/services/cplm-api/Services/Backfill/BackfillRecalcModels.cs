using Traverse.CplmApi.Services.Config;

namespace Traverse.CplmApi.Services.Backfill;

// CHG-233 (data-gap backfill, Task 3.4) - the values the recalculation planner (Services/BackfillRecalcPlanner.cs) works on.

/// <summary>A registered loop of the backfill: the site and loop type decide which bundle governs it and its class pack.
/// <see cref="AssetUuid"/> = the registry's asset (cpm.loop_registry.asset_id), sent to the job so recalculated rows carry
/// the live rows' asset_uuid; null when unknown.</summary>
public sealed record BackfillLoop(string LoopId, string Site, string LoopType, Guid? AssetUuid = null)
{
    /// <summary>The gate profile (class pack) the engine selects PROFILE bundles by.</summary>
    public string ProfileId => ConfigStore.ProfileIdFor(LoopType);
}

/// <summary>
/// A configuration deployment the engine applied (cpm.config_deployment past its APPLY acknowledgements): the bundle hash, its
/// scope (SITE / PROFILE / LOOP; <see cref="ScopeRef"/> = the profile id or the loop id, empty for SITE) and the time it took
/// effect. <see cref="Inherits"/> = a LOOP version that hands the loop back to the PROFILE / SITE bundle (CHG-223).
/// </summary>
public sealed record BackfillDeployment(string ContentHash, string Site, string ScopeKind, string ScopeRef, bool Inherits, long EffectiveFromMs);

/// <summary>The deployments up to the last mark (oldest first) and each deployed bundle's own layer values as the live engine
/// applies them (BackfillRecalcPlanner.LiveBundleProperties): hash -> JSON, or null when the bundle content is not found.</summary>
public sealed record BackfillBundleHistory(IReadOnlyList<BackfillDeployment> Deployments, Func<string, string?> Properties)
{
    public static readonly BackfillBundleHistory None = new(Array.Empty<BackfillDeployment>(), _ => null);
}

/// <summary>The stored LIVE / flink row of a window (the newest when several bundles wrote it).</summary>
public sealed record StoredGateWindow(string LoopId, string WindowKind, long WindowEndMs, bool Incomplete);

/// <summary>One window the job must emit.</summary>
public sealed record BackfillTarget(string LoopId, string WindowKind, long WindowEndMs);

/// <summary>Consecutive 15-min marks [FromMs, ToMs] of one loop and window kind (how targets travel in --targets-b64).</summary>
public sealed record BackfillTargetRange(string LoopId, string WindowKind, long FromMs, long ToMs);

/// <summary>Consecutive 15-min window ends [FromMs, ToMs], whatever the loop or kind (a segment's planned target ends).</summary>
public sealed record BackfillEndRange(long FromMs, long ToMs);

/// <summary>The rows a run inserted or replaced (they carry its analysis_run_id), per window end.</summary>
public sealed record UpdatedGateWindow(Guid AnalysisRunId, long WindowEndMs, long Rows);

/// <summary>The marks of a backfill. <see cref="HistorianOnly"/>: the first mark is older than the gate results kept.</summary>
public sealed record BackfillRecalcWindow(long FirstMarkMs, long LastMarkMs, long ReadFromMs, int PersistenceWindows, bool HistorianOnly)
{
    public bool Empty => LastMarkMs < FirstMarkMs;
}

/// <summary>
/// What a backfill asked for, from its LOADED event; stored on every run of it so the monitor can plan the next segment and
/// report without the event. <see cref="PlanAtMs"/> = the LOADED event's time: a redelivered event plans the same marks.
/// </summary>
public sealed record BackfillRunInfo(Guid BackfillId, IReadOnlyList<string> LoopIds, long FromMs, long ToMs, string Mode,
    long Published, long PlanAtMs)
{
    /// <summary>The LOADED event's request, planned as of its own time (the clock when the time is missing or ahead).</summary>
    public static BackfillRunInfo From(BackfillRunEvent loaded, DateTimeOffset now)
    {
        var at = loaded.At == DateTimeOffset.MinValue || loaded.At > now ? now : loaded.At;
        return new BackfillRunInfo(loaded.BackfillId, loaded.LoopIds, loaded.FromMs, loaded.ToMs, BackfillGateRule.NormalizeMode(loaded.Mode),
            loaded.Published, at.ToUnixTimeMilliseconds());
    }

    /// <summary>cplm-api's event for this backfill (origin cplm-api).</summary>
    public BackfillRunEvent Event(string state, DateTimeOffset at) =>
        new(BackfillId, state, LoopIds, FromMs, ToMs, Mode, Published, BackfillRunEvent.CplmApiOrigin, at);
}

/// <summary>
/// One submission: loops that run under the same configuration over [FirstMarkMs, LastMarkMs]. <see cref="Targets"/> null =
/// every mark of the submission (--targets-b64 left out). <see cref="BundleHash"/> null = no bundle governs (none passed).
/// <see cref="Index"/> = the configuration segment (cut at deployments); <see cref="Chunk"/> = the part of it this job
/// calculates: its time chunk (CHG-233 3.4b: at most Cplm:Backfill:MaxMarkHoursPerJob hours of marks) times its loop batch
/// (6.2d: at most Cplm:Backfill:MaxLoopsPerJob loops), numbered chunk-major (time chunk x batches + batch). Both are stable
/// for one LOADED event and one MaxLoopsPerJob (recorded as <see cref="BackfillRecalcPlan.MaxLoopsPerJob"/>).
/// </summary>
public sealed record BackfillRecalcSegment(int Index, IReadOnlyList<BackfillLoop> Loops, long FirstMarkMs, long LastMarkMs, long ReadFromMs,
    string? BundleHash, string? BundlePropertiesJson, IReadOnlyList<BackfillTargetRange>? Targets, int TargetCount, int Chunk = 0)
{
    public bool HasWork => Targets is null || TargetCount > 0;
    /// <summary>The submission's identity within its backfill (one analysis run each).</summary>
    public (int Segment, int Chunk) Part => (Index, Chunk);
}

/// <summary>The recalculation of one backfill: its marks and its segments (indexes are stable for the same event).</summary>
public sealed record BackfillRecalcPlan(BackfillRunInfo Info, IReadOnlyList<BackfillLoop> Loops, BackfillRecalcWindow Window,
    IReadOnlyList<BackfillRecalcSegment> Segments)
{
    public long FirstMarkMs => Window.FirstMarkMs;
    public long LastMarkMs => Window.LastMarkMs;
    public long ReadFromMs => Window.ReadFromMs;
    public bool HistorianOnly => Window.HistorianOnly;
    /// <summary>Final-review C-I2: the fused window kinds the plan targets (Cplm:Backfill:WindowKinds), passed to the job as
    /// --fuse-window-kinds so the job and cplm-api can never disagree on them.</summary>
    public IReadOnlyList<string> WindowKinds { get; init; } = BackfillRecalcPlanner.DefaultWindowKinds;
    /// <summary>6.2d: the loops-per-job limit the plan was cut with (0 = none); written on every part and the queue marker so a
    /// replan after a restart, deploy or setting change cuts the same parts.</summary>
    public int MaxLoopsPerJob { get; init; }
    /// <summary>CHG-239: false = the jobs run with <c>--evidence-emit none</c>; written on every part and the queue marker so a
    /// re-plan keeps what the first part used.</summary>
    public bool EvidenceEnabled { get; init; } = true;
    /// <summary>6.2g: the loop ids of every batch, per segment index, as cut; written on every part and the queue marker (key
    /// <c>peer_batches</c>) so a re-plan cuts the same parts. Null = the sorted 6.2d cut (a plan of the old release): no marker.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<IReadOnlyList<string>>>? BatchesBySegment { get; init; }
    /// <summary>CHG-239 (6.2i): the run's loaded range, sent to every job as <c>--gap-from-ms</c> / <c>--gap-to-ms</c> so the System
    /// Response replay is limited to the gap +/- the longest capture; written on every part (<c>gap_from_ms</c> / <c>gap_to_ms</c>).
    /// Null = a part planned before this change: none sent (the job replays everything, as before).</summary>
    public long? GapFromMs { get; init; }
    public long? GapToMs { get; init; }
}

/// <summary>The analysis_run.manifest keys a BACKFILL run is written with (CplmRecomputeService.BackfillManifest) and read
/// back by (BackfillRecalcStore.ParseRun). <see cref="Mode"/> is the one the result consumer reads (Task 3.3).</summary>
public static class BackfillManifestKeys
{
    public const string Mode = "mode";
    public const string BackfillId = "backfill_id";
    public const string Segment = "segment";
    /// <summary>CHG-233 (3.4b): the chunk of the segment the run calculates (a run written without it is chunk 0).</summary>
    public const string Chunk = "chunk";
    /// <summary>CHG-233 (6.2d): the Cplm:Backfill:MaxLoopsPerJob the backfill was planned with (0 = no limit). Part identity
    /// (segment, chunk) holds only for that value, so a replan reads it back; a manifest without it was planned without batches.</summary>
    public const string MaxLoopsPerJob = "max_loops_per_job";
    /// <summary>CHG-239 (6.2f): whether the part's job emits evidence (Cplm:Backfill:EvidenceEnabled when planned); a manifest
    /// without it was planned before the switch existed (evidence on).</summary>
    public const string EvidenceEnabled = "evidence_enabled";
    /// <summary>CHG-239 (6.2g): {segment: [[loop ids of batch 0], [batch 1], ...]}; absent = planned by the old release (sorted cut).</summary>
    public const string PeerBatches = "peer_batches";
    /// <summary>CHG-239 (6.2i): the loaded range sent to the job as --gap-from-ms / --gap-to-ms; absent = a part planned before
    /// this change (no gap arguments).</summary>
    public const string GapFromMs = "gap_from_ms";
    public const string GapToMs = "gap_to_ms";
    public const string BackfillLoopIds = "backfill_loop_ids";
    public const string FromMs = "from_ms";
    public const string ToMs = "to_ms";
    public const string Published = "published";
    public const string PlanAtMs = "plan_at_ms";
    public const string FirstMarkMs = "first_mark_ms";
    public const string LastMarkMs = "last_mark_ms";
    /// <summary>Set once DONE or FAILED was published: the monitor no longer follows the backfill.</summary>
    public const string Closed = "recalc_closed";
    /// <summary>The segment's planned target window ends, [[from, to], ...] (the plant days the run invalidates).</summary>
    public const string TargetEnds = "target_ends";
    /// <summary>The gate-results end offsets {partition: offset} when Flink reported the job FINISHED, and when that was seen.</summary>
    public const string ResultEndOffsets = "result_end_offsets";
    public const string FinishedSeenMs = "finished_seen_ms";
    /// <summary>Final-review B-I1: true on the queue marker of a backfill whose recalculation waits for another backfill's job
    /// (BackfillRecalcQueue); the marker is a BACKFILL analysis_run row without a job.</summary>
    public const string RecalcQueue = "recalc_queue";
}

/// <summary>An analysis_run row of a backfill (purpose BACKFILL), with what its manifest says about the backfill.</summary>
public sealed record BackfillRunRow(Guid AnalysisRunId, string State, string? FlinkJobId, DateTimeOffset CreatedAt, string? Error,
    int Segment, long FirstMarkMs, long LastMarkMs, BackfillRunInfo Info)
{
    public bool Terminal => State is "FINISHED" or "FAILED" or "CANCELED" or "SUBMIT_FAILED";
    public bool Succeeded => State == "FINISHED";
    /// <summary>CHG-233 (3.4b): the chunk of <see cref="Segment"/> the run calculates (0 when the manifest has none).</summary>
    public int Chunk { get; init; }
    /// <summary>6.2d: the loops-per-job limit the backfill was planned with (0 = none); null = the manifest records none (planned
    /// before batches existed: no limit).</summary>
    public int? MaxLoopsPerJob { get; init; }
    /// <summary>CHG-239: the evidence switch the backfill was planned with; null = the manifest records none (evidence on).</summary>
    public bool? EvidenceEnabled { get; init; }
    /// <summary>6.2g: the batches the backfill was cut into (<see cref="BackfillManifestKeys.PeerBatches"/>); null = none recorded.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<IReadOnlyList<string>>>? PeerBatches { get; init; }
    /// <summary>6.2i: the gap the part was planned with (gap_from_ms / gap_to_ms); null = planned before it existed.</summary>
    public long? GapFromMs { get; init; }
    public long? GapToMs { get; init; }
    /// <summary>The submission this run is (BackfillRecalcSegment.Part).</summary>
    public (int Segment, int Chunk) Part => (Segment, Chunk);
    /// <summary>The segment's planned target window ends (written at submission; deterministic).</summary>
    public IReadOnlyList<BackfillEndRange> TargetEnds { get; init; } = Array.Empty<BackfillEndRange>();
    /// <summary>The gate-results end offsets taken when Flink reported the job FINISHED: the job's records lie below them.</summary>
    public IReadOnlyDictionary<int, long>? ResultEndOffsets { get; init; }
    public long? FinishedSeenMs { get; init; }
    /// <summary>Final-review B-I1: the backfill's queue marker, not a submission (BackfillRecalcQueue).</summary>
    public bool QueueMarker { get; init; }
}
