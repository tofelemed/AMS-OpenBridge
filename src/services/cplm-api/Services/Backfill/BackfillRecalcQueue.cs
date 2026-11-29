namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-233 (final review B-I1) - ONE bounded recalculation at a time across every backfill, not only inside one. Each 48 h job
/// is sized to run alone next to the streaming jobs (plan Task 3.4b), so a second backfill's job must wait for the first:
///   - a backfill is OPEN until DONE or FAILED is published (BackfillRecalcSql.Close); while open it is ACTIVE once it has a
///     submission (an analysis run with or without its job yet, running, or finished while its rows are still draining into
///     the gate-results table), or QUEUED while it has only its queue marker;
///   - a LOADED event that finds another open backfill (active or queued) does not submit: RECALCULATING is published as
///     usual and a queue marker is written (a BACKFILL analysis_run row in state QUEUED, no job, the backfill's manifest
///     with recalc_queue = true), so the wait survives a restart;
///   - the monitor starts the oldest queued backfill (by its LOADED time, then by when it was queued) only when no open
///     backfill is active; the marker is then marked STARTED and the backfill's first part is submitted as usual.
/// Pure (no database): the consumer and the monitor decide with it; the flow tests call it through them.
/// </summary>
public static class BackfillRecalcQueue
{
    public const string QueuedState = "QUEUED";
    public const string StartedState = "STARTED";

    /// <summary>Another backfill is open (its job running or draining, or itself queued): <paramref name="backfillId"/> waits.</summary>
    public static bool Busy(IEnumerable<BackfillRunRow> open, Guid backfillId) => open.Any(r => r.Info.BackfillId != backfillId);

    /// <summary>The open backfills with a submission: their runs (markers left out), per backfill.</summary>
    public static IReadOnlyList<List<BackfillRunRow>> Active(IEnumerable<BackfillRunRow> open) =>
        open.Where(r => !r.QueueMarker).GroupBy(r => r.Info.BackfillId)
            .Select(g => g.OrderBy(r => r.Segment).ThenBy(r => r.Chunk).ToList()).ToList();

    /// <summary>The queue marker to start now: the oldest by LOADED time (then queued time), or null while any open backfill
    /// is active (a job runs or drains) or nothing waits.</summary>
    public static BackfillRunRow? Next(IReadOnlyCollection<BackfillRunRow> open)
    {
        if (open.Any(r => !r.QueueMarker)) return null;
        return open.Where(r => r.QueueMarker)
            .OrderBy(r => r.Info.PlanAtMs).ThenBy(r => r.CreatedAt).ThenBy(r => r.Info.BackfillId)
            .FirstOrDefault();
    }

    /// <summary>Queue markers of active backfills still in state QUEUED (started before a crash marked them): marked STARTED.</summary>
    public static IEnumerable<BackfillRunRow> StaleMarkers(IReadOnlyCollection<BackfillRunRow> open)
    {
        var active = open.Where(r => !r.QueueMarker).Select(r => r.Info.BackfillId).ToHashSet();
        return open.Where(r => r.QueueMarker && r.State == QueuedState && active.Contains(r.Info.BackfillId));
    }

    /// <summary>Final-review minor (b): a job handed to Flink and not ended that has run past the time limit (from its
    /// submission; <paramref name="timeoutMinutes"/> below 1 = 180).</summary>
    public static bool TimedOut(BackfillRunRow run, DateTimeOffset now, int timeoutMinutes) =>
        run.FlinkJobId is not null && !run.Terminal && !run.QueueMarker
        && now - run.CreatedAt >= TimeSpan.FromMinutes(timeoutMinutes >= 1 ? timeoutMinutes : 180);

    /// <summary>The queue marker's manifest: the backfill as the monitor reads it back (BackfillRecalcStore.ParseRun), as of
    /// the LOADED event's plan, so its first / last marks equal the parts' (the episode rebuild reads them from any run).</summary>
    public static IReadOnlyDictionary<string, object?> Manifest(BackfillRecalcPlan plan) => new Dictionary<string, object?>
    {
        ["idempotency_key"] = $"backfill:{plan.Info.BackfillId}:queue",
        [BackfillManifestKeys.RecalcQueue] = true,
        [BackfillManifestKeys.Mode] = BackfillGateRule.NormalizeMode(plan.Info.Mode),
        [BackfillManifestKeys.BackfillId] = plan.Info.BackfillId.ToString(),
        [BackfillManifestKeys.Segment] = -1,
        [BackfillManifestKeys.Chunk] = 0,
        [BackfillManifestKeys.MaxLoopsPerJob] = plan.MaxLoopsPerJob,
        [BackfillManifestKeys.EvidenceEnabled] = plan.EvidenceEnabled,
        [BackfillManifestKeys.PeerBatches] = plan.BatchesBySegment,
        [BackfillManifestKeys.GapFromMs] = plan.GapFromMs,
        [BackfillManifestKeys.GapToMs] = plan.GapToMs,
        [BackfillManifestKeys.BackfillLoopIds] = plan.Info.LoopIds,
        [BackfillManifestKeys.FromMs] = plan.Info.FromMs,
        [BackfillManifestKeys.ToMs] = plan.Info.ToMs,
        [BackfillManifestKeys.Published] = plan.Info.Published,
        [BackfillManifestKeys.PlanAtMs] = plan.Info.PlanAtMs,
        [BackfillManifestKeys.FirstMarkMs] = plan.FirstMarkMs,
        [BackfillManifestKeys.LastMarkMs] = plan.LastMarkMs,
    };

    /// <summary>Why a plan needs no job (DONE at once, no note when nothing is missing or incomplete); null when it has work.</summary>
    public static (bool NoWork, string? Note) NoWork(BackfillRecalcPlan plan) =>
        plan.HistorianOnly ? (true, BackfillRecalcPlanner.TooOld)
        : plan.Segments.Any(s => s.HasWork) ? (false, null)
        : (true, plan.Loops.Count == 0 ? NoLoop : null);

    public const string NoLoop = "no registered loop to recalculate";
}
