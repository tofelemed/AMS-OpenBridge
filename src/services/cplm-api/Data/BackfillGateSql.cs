using Traverse.CplmApi.BackgroundServices;

namespace Traverse.CplmApi.Data;

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.3) - the statements behind a recalculated (purpose BACKFILL) gate result, run by
/// <see cref="Services.Backfill.BackfillGateWriter"/> in one transaction per row. The rule itself is
/// <see cref="Services.Backfill.BackfillGateRule"/>; tables from database/scripts/72_cplm_backfill_recalc.sql.
/// Every statement names the row by (id, window_end), so the plant's partitioned table and the lab's hypertable both
/// prune to one partition.
/// </summary>
public static class BackfillGateSql
{
    /// <summary>
    /// The LIVE / flink row of the window, whatever its bundle hash; when several bundles wrote the window, the newest by
    /// created_at (the one the readers show for that window end). Locked for the rest of the transaction. The gate statuses
    /// (payload->'gates') complete the row's fingerprint (final-review B-I2: an equal recalculation is not written).
    /// </summary>
    public const string FindLive = """
        SELECT id, window_end, diagnosis, COALESCE(sample_count, 0) AS sample_count, bundle_hash, analysis_run_id,
               (payload->'gates')::text AS gates
        FROM analytics.cplm_gate_results
        WHERE loop_id = @loopId AND window_kind = @windowKind AND window_end = @winEnd
          AND purpose = 'LIVE' AND source = 'flink'
        ORDER BY created_at DESC
        LIMIT 1
        FOR UPDATE
        """;

    /// <summary>
    /// A missing window: the live consumer's INSERT column list verbatim (bound with source 'flink', purpose 'LIVE'), but
    /// never an update - a row of the same key would have been found by <see cref="FindLive"/>; 0 rows = skipped.
    /// </summary>
    public static readonly string InsertLive =
        CplmResultConsumerService.GateUpsertSql[..CplmResultConsumerService.GateUpsertSql.IndexOf("ON CONFLICT", StringComparison.Ordinal)]
        + "ON CONFLICT (loop_id, window_kind, window_end, source, bundle_hash) DO NOTHING";

    /// <summary>
    /// Fix round 1 (controller ruling I2): a replacement takes the job's bundle hash, so it must not land on the unique key
    /// (loop_id, window_kind, window_end, source, bundle_hash) of ANOTHER row. TRUE = skip the replacement.
    /// </summary>
    public const string HashHeldByAnotherRow = """
        SELECT EXISTS (SELECT 1 FROM analytics.cplm_gate_results
                       WHERE loop_id = @loopId AND window_kind = @windowKind AND window_end = @winEnd
                         AND source = 'flink' AND bundle_hash = @bundleHash AND id <> @id)
        """;

    /// <summary>The old version, before it is replaced. analysis_run_id = the run that replaced it.</summary>
    public const string CopyToRevision = """
        INSERT INTO analytics.cplm_gate_result_revision
            (loop_id, window_kind, window_end, old_diagnosis, old_sample_count, old_bundle_hash, old_payload, analysis_run_id)
        SELECT loop_id, window_kind, window_end, diagnosis, sample_count, bundle_hash, payload, @analysisRunId
        FROM analytics.cplm_gate_results
        WHERE id = @id AND window_end = @winEnd
        """;

    /// <summary>
    /// Replace in place (the found row, by its identity - never a second LIVE row): every value of the recalculation, its
    /// run id, stamped payload, bundle hash and result revision, so the row, its payload and its method_run_ids agree
    /// (controller ruling I2; the previous hash is in the revision row). Loop, window, purpose and source stay.
    /// The sample-count guard repeats the rule's, so a row can never lose samples here.
    /// </summary>
    public const string ReplaceInPlace = """
        UPDATE analytics.cplm_gate_results SET
            window_start = @winStart, sample_count = @samples,
            mae = @mae, rmse = @rmse, iae = @iae, good_error_pct = @goodErrorPct,
            acf_period_s = @acfPeriodS, acf_regularity = @acfRegularity,
            effort_ratio = @effortRatio, triangularity = @triangularity, horch_oddness = @horchOddness,
            phase_area_norm_per_cycle = @phaseArea, corner_score = @cornerScore,
            travel_per_day = @travelPerDay, reversals_per_hour = @reversalsPerHour,
            harmonic_amplitude_ratio = @harmAmpRatio, harmonic_energy_ratio = @harmEnergyRatio,
            diagnosis = @diagnosis, severity = @severity, confidence = @confidence, payload = @payload,
            method_run_ids = @methodRunIds, bundle_hash = @bundleHash, context_revision = @contextRevision,
            result_revision = @resultRevision,
            analysis_run_id = @analysisRunId, source_commit = @sourceCommit, jar_sha256 = @jarSha256,
            dataset_hash = @datasetHash, created_at = NOW()
        WHERE id = @id AND window_end = @winEnd AND COALESCE(sample_count, 0) <= @samples
        """;

    /// <summary>The run's mode; '' when the run has none, no row when the run is unknown.</summary>
    public const string RunMode = "SELECT COALESCE(manifest->>'mode', '') FROM analytics.analysis_run WHERE analysis_run_id = @id";

    /// <summary>One batch of revisions past the retention (ix_cplm_gate_result_revision_replaced).</summary>
    public const string PruneRevisions = """
        DELETE FROM analytics.cplm_gate_result_revision
        WHERE revision_id IN (SELECT revision_id FROM analytics.cplm_gate_result_revision
                              WHERE replaced_at < @cutoff ORDER BY revision_id LIMIT @batch)
        """;
}
