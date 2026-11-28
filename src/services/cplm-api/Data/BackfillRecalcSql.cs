namespace Traverse.CplmApi.Data;

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.4) - the statements behind the recalculation after a backfill, run by
/// <see cref="Services.Backfill.BackfillRecalcStore"/>. Gate rows are named by (loop, kind, window end) or by analysis_run_id,
/// with a window_end range, so the plant's partitioned table prunes to the backfill's days.
/// </summary>
public static class BackfillRecalcSql
{
    /// <summary>The registered loops, with the asset the live rows carry as asset_uuid (null when the registry has none).</summary>
    public const string Loops = """
        SELECT loop_id, COALESCE(site, '') AS site, COALESCE(loop_type, '') AS loop_type, asset_id
        FROM cpm.loop_registry WHERE loop_id = ANY(@ids)
        """;

    /// <summary>The largest persistence history the loops' newest live 24 h results asked for (0 when none says).</summary>
    public const string PersistenceWindows = """
        SELECT COALESCE(MAX(CASE WHEN g.p ~ '^[0-9]{1,4}$' THEN g.p::int END), 0)
        FROM unnest(@ids::text[]) AS l(loop_id)
        CROSS JOIN LATERAL (
            SELECT r.payload->>'persistence_windows_required' AS p
            FROM analytics.cplm_gate_results r
            WHERE r.loop_id = l.loop_id AND r.window_kind = '24h' AND r.purpose = 'LIVE' AND r.source = 'flink'
            ORDER BY r.window_end DESC
            LIMIT 1) g
        """;

    /// <summary>
    /// The deployments the engine applied (every required worker ACKed APPLY: PROBING, ACTIVE_VERIFIED, or ROLLED_BACK
    /// later), effective at their scheduled time, up to the last mark, oldest first; with the bundle's layers as broadcast
    /// (BundleEnvelope sends cpm.gate_config_bundle.layers verbatim).
    /// </summary>
    public const string Deployments = """
        SELECT d.bundle_id, d.content_hash, b.site, b.scope_kind, COALESCE(b.scope_ref, '') AS scope_ref,
               (b.resolved ? 'inherit') AS inherits, COALESCE(d.scheduled_for, d.created_at) AS effective_from,
               b.layers::text AS layers
        FROM cpm.config_deployment d
        JOIN cpm.gate_config_bundle b ON b.bundle_id = d.bundle_id
        WHERE d.state IN ('PROBING', 'ACTIVE_VERIFIED', 'ROLLED_BACK')
          AND b.scope_kind IN ('SITE', 'PROFILE', 'LOOP')
          AND b.site = ANY(@sites)
          AND COALESCE(d.scheduled_for, d.created_at) <= @until
        ORDER BY COALESCE(d.scheduled_for, d.created_at), d.created_at
        """;

    /// <summary>The stored LIVE / flink window rows of the range - the newest per window, as the result consumer's lookup
    /// (BackfillGateSql.FindLive) picks it, of the fused kinds only (@kinds = Cplm:Backfill:WindowKinds). The planner derives
    /// the missing and incomplete marks from them.</summary>
    public const string StoredWindows = """
        SELECT DISTINCT ON (loop_id, window_kind, window_end)
               loop_id, window_kind, window_end, COALESCE(diagnosis = 'INSUFFICIENT_DATA', false) AS incomplete
        FROM analytics.cplm_gate_results
        WHERE loop_id = ANY(@ids) AND window_kind = ANY(@kinds)
          AND window_end >= @first AND window_end <= @last
          AND purpose = 'LIVE' AND source = 'flink'
        ORDER BY loop_id, window_kind, window_end, created_at DESC
        """;

    private const string RunColumns = "SELECT analysis_run_id, state, flink_job_id, created_at, error, manifest::text AS manifest FROM analytics.analysis_run";

    /// <summary>Every run of one backfill (ix_analysis_run_backfill).</summary>
    public const string Runs = RunColumns + """

        WHERE purpose = 'BACKFILL' AND manifest->>'backfill_id' = @id
        ORDER BY created_at
        """;

    /// <summary>The runs of the backfills the monitor still follows (not closed).</summary>
    public const string OpenRuns = RunColumns + """

        WHERE purpose = 'BACKFILL' AND manifest ? 'backfill_id' AND manifest->>'recalc_closed' IS DISTINCT FROM 'true'
        ORDER BY created_at
        """;

    /// <summary>Final-review B-I1: the queue marker of a backfill whose recalculation waits for another backfill's job - a
    /// BACKFILL row in state QUEUED without a job, its manifest the backfill's (BackfillRecalcQueue.Manifest). The monitor
    /// starts the oldest (by LOADED time) once no backfill job is active; Close ends it with the backfill.</summary>
    public const string Queue = """
        INSERT INTO analytics.analysis_run (analysis_run_id, loop_id, purpose, state, manifest)
        VALUES (@id, @loop, 'BACKFILL', 'QUEUED', @manifest::jsonb)
        """;

    /// <summary>The gate-results end offsets taken when Flink reported the run's job FINISHED, and when (fix round 1).</summary>
    public const string SetResultEndOffsets = """
        UPDATE analytics.analysis_run
        SET manifest = manifest || jsonb_build_object('result_end_offsets', @offsets::jsonb, 'finished_seen_ms', @seen::bigint)
        WHERE analysis_run_id = @id
        """;

    /// <summary>DONE or FAILED was published: the monitor stops following the backfill.</summary>
    public const string Close = """
        UPDATE analytics.analysis_run
        SET manifest = manifest || jsonb_build_object('recalc_closed', 'true', 'recalc_closed_at', now())
        WHERE purpose = 'BACKFILL' AND manifest->>'backfill_id' = @id
        """;

    /// <summary>The rows the runs inserted or replaced (both stamp the run's id), per run and window end
    /// (ix_cplm_gate_results_analysis_run).</summary>
    public const string UpdatedWindows = """
        SELECT analysis_run_id, window_end, count(*) AS n
        FROM analytics.cplm_gate_results
        WHERE analysis_run_id = ANY(@ids) AND window_end >= @first AND window_end <= @last
        GROUP BY analysis_run_id, window_end
        """;

    /// <summary>Plant days whose stored KPI day is out of date (Task 3.5 stores them again); a day already listed is renewed.</summary>
    public const string InvalidateDays = """
        INSERT INTO analytics.cplm_kpi_day_invalidation (plant_day, analysis_run_id, invalidated_at)
        SELECT d.day, d.run, now() FROM unnest(@days::date[], @runs::uuid[]) AS d(day, run)
        ON CONFLICT (plant_day) DO UPDATE SET analysis_run_id = EXCLUDED.analysis_run_id, invalidated_at = EXCLUDED.invalidated_at
        """;
}
