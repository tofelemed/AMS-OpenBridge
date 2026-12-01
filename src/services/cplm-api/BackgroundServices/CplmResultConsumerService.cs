// Extraction Phase 4 COPY of AMS.Api BackgroundServices/CplmResultConsumerService.cs — mechanical
// transforms only (namespace, local KafkaOptions, local IotDbWriteClient).
// SAME consumer group id as the AMS.Api original: the two processes must
// NEVER consume simultaneously (partition split = silent half-persistence).
// Gated by Cplm:ConsumersEnabled. AMS.Api original deleted in Phase 6.
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.Infrastructure;
using Traverse.CplmApi.Services;   // CHG-238: ConsumerRebalance.WithRetryRebalance
using Npgsql;
using NpgsqlTypes;
using System.Text.Json;

namespace Traverse.CplmApi.BackgroundServices;

using static Traverse.CplmApi.Services.ResultPayloadReader;

/// <summary>
/// CPLM Phase 3 — persists the three CPLM result streams into Postgres:
///   traverse.cpa.clpm.gate.results.v1   → analytics.cplm_gate_results
///   traverse.cpa.clpm.feature.short.v1  → analytics.cplm_short_feature_results
///   traverse.cpa.clpm.feature.long.v1   → analytics.cplm_long_feature_results
///
/// Ported from the CPA reference KpiConsumerService with deliberate upgrades:
///   * self-healing DDL on startup (same statements as 30_cplm_analytics_schema.sql),
///     so an existing Postgres volume converges without a wipe
///   * at-least-once: offsets are stored only after a successful persist
///     (CPA auto-committed before persisting, silently losing rows on DB errors).
///     CHG-238: every record runs through ConsumerDbRetry - a transient database error seeks the
///     partition back to the record and retries it (1 s doubling to 30 s) until it is stored; a
///     permanent one (unparseable, refused for good) is skipped, counted and logged with its identity
///   * idempotent upsert on (loop_id, window_kind, window_end, source) —
///     replays and redeliveries update in place instead of appending duplicates
///   * parse failures are logged (CPA swallowed them with an empty catch)
///   * topics/group configurable via the Cplm section (CPA hard-coded them)
///
/// Deliberately preserved from CPA: missing/non-numeric JSON values coerce to
/// 0.0 (never SQL NULL) — downstream ranking/readiness logic depends on it.
/// The full raw message goes to the payload JSONB column; the 17 gate statuses
/// and versions are only there.
///
/// Not here: SignalR loop-stream broadcast, and the IoTDB KPI history — CHG-102 moved it to
/// KpiHistoryConsumerService (own group, LIVE only, retried until IoTDB accepts the row).
/// </summary>
public sealed class CplmResultConsumerService : BackgroundService
{
    private const string Name = "results";
    private readonly ILogger<CplmResultConsumerService> _logger;
    private readonly NpgsqlDataSource _dataSource;
    private readonly CplmOptions _options;
    private readonly Traverse.CplmApi.Services.FeaturePartitionOptions _partitions;
    private readonly Traverse.CplmApi.Services.ConsumerHeartbeat _heartbeat;
    private readonly Traverse.CplmApi.Services.SingleMemberGuard _guard;
    private readonly Traverse.CplmApi.Services.Backfill.BackfillGateWriter _backfill;
    private readonly Traverse.CplmApi.Services.Backfill.GateResultsPositions _positions;
    private readonly IConsumer<string, string> _consumer;
    private readonly Traverse.CplmApi.Services.ConsumerDbRetry _retry;

    public CplmResultConsumerService(
        ILogger<CplmResultConsumerService> logger,
        IOptions<KafkaOptions> kafkaOptions,
        IOptions<CplmOptions> cplmOptions,
        IOptions<Traverse.CplmApi.Services.FeaturePartitionOptions> partitionOptions,
        Traverse.CplmApi.Services.ConsumerHeartbeat heartbeat,
        Traverse.CplmApi.Services.SingleMemberGuard guard,
        Traverse.CplmApi.Services.Backfill.BackfillGateStats backfillStats,
        Traverse.CplmApi.Services.Backfill.GateResultsPositions positions,
        [FromKeyedServices("cplm")] NpgsqlDataSource dataSource,
        Traverse.CplmApi.Services.Backfill.IBackfillKpiHistory? backfillHistory = null,   // CHG-233: KPI history of stored rows
        Traverse.CplmApi.Services.ConsumerRetryStats? retryStats = null,                  // CHG-238: /health database state
        IOptions<Traverse.CplmApi.Services.Backfill.BackfillRecalcOptions>? backfillOptions = null)   // CHG-242: Cplm:Backfill
    {
        _logger = logger;
        _dataSource = dataSource;
        _options = cplmOptions.Value;
        _partitions = partitionOptions.Value;
        _heartbeat = heartbeat;
        _guard = guard;
        // CHG-242: Cplm:Backfill:AssumedQualityMayReplace (default true, owner decision Q2) - a recalculated result on assumed
        // historian quality may replace a stored one when it holds more samples
        var assumedMayReplace = backfillOptions?.Value.AssumedQualityMayReplace ?? true;
        _backfill = new Traverse.CplmApi.Services.Backfill.BackfillGateWriter(logger, backfillStats, history: backfillHistory,
            assumedQualityMayReplace: assumedMayReplace);
        logger.LogInformation("Recalculated results on historian data without a stored quality replace a stored result {Rule} (Cplm:Backfill:AssumedQualityMayReplace={On})",
            assumedMayReplace ? "only when they hold more samples" : "never", assumedMayReplace);
        _positions = positions;

        var config = new ConsumerConfig
        {
            BootstrapServers = kafkaOptions.Value.BootstrapServers,
            GroupId = _options.ConsumerGroupId,
            // STR-06: static membership. Names the intended sole member explicitly and
            // avoids a full rebalance on every restart of this service.
            GroupInstanceId = _options.ConsumerGroupId + "-sole",
            // Earliest: on first deploy, ingest results already sitting in the
            // topics (30 d retention on gate results) instead of only new ones.
            AutoOffsetReset = AutoOffsetReset.Earliest,
            // At-least-once: auto-commit is fine, but only offsets we explicitly
            // Store() after a successful persist are ever committed.
            EnableAutoCommit = true,
            EnableAutoOffsetStore = false
        };
        _consumer = new ConsumerBuilder<string, string>(config)
            // STR-06: a second member would silently take half the partitions and
            // persist half the windows. Assert we hold all of them.
            // CHG-238 (review M-1): the sole-member check plus the retry's waiting partitions on assign / revoke / lost
            .WithRetryRebalance(parts =>
            {
                _guard.VerifySoleMembership(Name, parts);
                // CHG-233 fix (6.2c): seed the gate positions from the committed offsets, on this very handle
                Traverse.CplmApi.Services.Backfill.GateResultsSeed.Seed(_positions, _options.GateResultsTopic, parts,
                    p => _consumer.Committed(p, TimeSpan.FromSeconds(5)), _logger);
            }, () => _retry)
            .Build();
        // CHG-238: the gate position (backfill DONE check) advances only once a record is stored or deliberately skipped
        _retry = new Traverse.CplmApi.Services.ConsumerDbRetry(Name, new Traverse.CplmApi.Services.KafkaRecordCursor(_consumer),
            logger, heartbeat, retryStats, settled: TrackGatePosition);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();

        // Do not run without the tables. Postgres may still be starting when this
        // service comes up (57P03 on a cold stack), so retry with backoff instead
        // of failing fast — messages wait in Kafka either way.
        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat.Report("results", "ENSURING_SCHEMA"); // P3-11
            try
            {
                await EnsureSchemaAsync(stoppingToken);
                break;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CPLM analytics schema not ensured yet; retrying in 10s");
                try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
        if (stoppingToken.IsCancellationRequested) return;

        var topics = new[] { _options.GateResultsTopic, _options.ShortFeatureTopic, _options.LongFeatureTopic };
        _consumer.Subscribe(topics);
        _logger.LogInformation("CplmResultConsumerService subscribed to {Topics}", string.Join(", ", topics));

        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat.Report(Name, _retry.Phase); // P3-11: beats even when idle (500 ms poll); CHG-238: or WAITING_FOR_DATABASE
            try
            {
                var result = _consumer.Consume(TimeSpan.FromMilliseconds(500));
                if (result == null) continue;
                await HandleAsync(result, stoppingToken);
            }
            catch (ConsumeException ex)
            {
                _logger.LogError(ex, "Kafka consume error in CplmResultConsumerService");
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // record errors are judged inside HandleAsync (retried or skipped); this is anything else
                _logger.LogError(ex, "Unexpected error in the CPLM result consume loop");
                try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }

        _consumer.Close();
    }

    /// <summary>CHG-238: one consumed record through the shared retry (the loop's step; tests call it). Stored or Skipped: the
    /// offset is stored and the gate position recorded. Retrying: the partition was sought back to this record.</summary>
    internal async Task<Traverse.CplmApi.Services.RecordOutcome> HandleAsync(ConsumeResult<string, string> result, CancellationToken ct)
    {
        var outcome = await _retry.ProcessAsync(result, c => PersistAsync(result.Topic, result.Message.Value, c), ct);
        if (outcome == Traverse.CplmApi.Services.RecordOutcome.Stored)
            _heartbeat.ReportLag(Name, (long)(DateTimeOffset.UtcNow - result.Message.Timestamp.UtcDateTime).TotalMilliseconds);
        return outcome;
    }

    /// <summary>False: the record is not usable (logged here; skipped and counted by the retry). A database error is thrown.</summary>
    private Task<bool> PersistAsync(string topic, string? json, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(json)) return Task.FromResult(true);   // a tombstone: nothing to store
        if (topic == _options.GateResultsTopic) return PersistGateAsync(json, ct);
        if (topic == _options.ShortFeatureTopic) return PersistFeatureAsync(json, isLong: false, ct);
        if (topic == _options.LongFeatureTopic) return PersistFeatureAsync(json, isLong: true, ct);
        return Task.FromResult(true);   // unexpected topic - skip, don't wedge the partition
    }

    /// <summary>CHG-233 (Task 3.4): a gate record this consumer is done with (offset stored). The backfill monitor waits for
    /// these positions to pass the end offsets taken when a recalculation job finished. Bookkeeping only. CHG-238: called by
    /// the retry only for a record stored or deliberately skipped, never for one waiting on the database (nor a later one of
    /// its partition).</summary>
    private void TrackGatePosition(ConsumeResult<string, string> result)
    {
        if (result.Topic == _options.GateResultsTopic) _positions.Record(result.Partition.Value, result.Offset.Value);
    }

    // ── Gate results ─────────────────────────────────────────────────────────

    private async Task<bool> PersistGateAsync(string json, CancellationToken ct)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Unparseable gate result skipped: {Snippet}", Snippet(json));
            return false;
        }

        // N-1: every read of the record's own payload happens here, before the connection opens (a dry-run bind included)
        var loopId = RecordRejectedException.Parse(() => GetString(root, "loop_id") ?? GetString(root, "tagId"));
        if (string.IsNullOrWhiteSpace(loopId))
        {
            _logger.LogWarning("Gate result without loop_id/tagId skipped: {Snippet}", Snippet(json));
            return false;
        }

        // Poison-pill guard: window_end is the hypertable partition column
        // (NOT NULL). Without this check a missing/zero windowEndMs threw on
        // insert, the offset was never stored, and the 2s retry loop wedged all
        // three result streams on one message. Skip + advance, loudly.
        if (!RecordRejectedException.Parse(() => HasUsableWindowEnd(root)))
        {
            _logger.LogError("Gate result with missing/invalid windowEndMs skipped (loop {LoopId}): {Snippet}",
                loopId, Snippet(json));
            return false;
        }

        // CHG-233: a recalculated row (purpose BACKFILL) is mapped onto the LIVE row of its window - inserted, replaced in
        // place with a revision, or skipped, in one transaction (Services/Backfill/BackfillGateRule.cs). CHG-238: a transient
        // database error is thrown (the retry reads the row again); a row the database refuses for good is logged and counted
        // there (/health, backfill.failed) and skipped here, as is a row without its run id.
        RecordRejectedException.Parse(() => { using var probe = new NpgsqlCommand(); BindGateParameters(probe, root, loopId, json); });
        if (RecordRejectedException.Parse(() => Traverse.CplmApi.Services.Backfill.BackfillGateRule.IsBackfill(GetString(root, "purpose"))))
        {
            var action = await _backfill.PersistAsync(_dataSource, root, loopId, json, ct);
            return action is not (Traverse.CplmApi.Services.Backfill.BackfillGateAction.Failed
                or Traverse.CplmApi.Services.Backfill.BackfillGateAction.DroppedNoRun);
        }

        const string sql = GateUpsertSql;

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        BindGateParameters(cmd, root, loopId, json);
        await cmd.ExecuteNonQueryAsync(ct);
        return true;
    }

    /// <summary>
    /// v2.5 (1G.3, spec §1.6): the conflict target includes bundle_hash - the same window under
    /// the SAME configuration is refined in place (late data, sample_count guard), under a
    /// DIFFERENT configuration it is a new row. Public so ResultUpsertTests runs it verbatim.
    /// </summary>
    public const string GateUpsertSql = """
            INSERT INTO analytics.cplm_gate_results
                (loop_id, window_kind, window_start, window_end, sample_count,
                 mae, rmse, iae, good_error_pct, acf_period_s, acf_regularity,
                 effort_ratio, triangularity, horch_oddness, phase_area_norm_per_cycle,
                 corner_score, travel_per_day, reversals_per_hour,
                 harmonic_amplitude_ratio, harmonic_energy_ratio,
                 diagnosis, severity, confidence, payload, source,
                 method_run_ids, bundle_hash, context_revision, result_revision, purpose,
                 analysis_run_id, source_commit, jar_sha256, dataset_hash)
            VALUES
                (@loopId, @windowKind, @winStart, @winEnd, @samples,
                 @mae, @rmse, @iae, @goodErrorPct, @acfPeriodS, @acfRegularity,
                 @effortRatio, @triangularity, @horchOddness, @phaseArea,
                 @cornerScore, @travelPerDay, @reversalsPerHour,
                 @harmAmpRatio, @harmEnergyRatio,
                 @diagnosis, @severity, @confidence, @payload, @source,
                 @methodRunIds, @bundleHash, @contextRevision, @resultRevision, @purpose,
                 @analysisRunId, @sourceCommit, @jarSha256, @datasetHash)
            ON CONFLICT (loop_id, window_kind, window_end, source, bundle_hash) DO UPDATE SET
                window_start = EXCLUDED.window_start,
                sample_count = EXCLUDED.sample_count,
                mae = EXCLUDED.mae, rmse = EXCLUDED.rmse, iae = EXCLUDED.iae,
                good_error_pct = EXCLUDED.good_error_pct,
                acf_period_s = EXCLUDED.acf_period_s, acf_regularity = EXCLUDED.acf_regularity,
                effort_ratio = EXCLUDED.effort_ratio, triangularity = EXCLUDED.triangularity,
                horch_oddness = EXCLUDED.horch_oddness,
                phase_area_norm_per_cycle = EXCLUDED.phase_area_norm_per_cycle,
                corner_score = EXCLUDED.corner_score,
                travel_per_day = EXCLUDED.travel_per_day,
                reversals_per_hour = EXCLUDED.reversals_per_hour,
                harmonic_amplitude_ratio = EXCLUDED.harmonic_amplitude_ratio,
                harmonic_energy_ratio = EXCLUDED.harmonic_energy_ratio,
                diagnosis = EXCLUDED.diagnosis, severity = EXCLUDED.severity,
                confidence = EXCLUDED.confidence, payload = EXCLUDED.payload,
                method_run_ids = EXCLUDED.method_run_ids, context_revision = EXCLUDED.context_revision,
                result_revision = EXCLUDED.result_revision, purpose = EXCLUDED.purpose,
                analysis_run_id = EXCLUDED.analysis_run_id, source_commit = EXCLUDED.source_commit,
                jar_sha256 = EXCLUDED.jar_sha256, dataset_hash = EXCLUDED.dataset_hash,
                created_at = NOW()
            WHERE EXCLUDED.sample_count >= analytics.cplm_gate_results.sample_count
            """;

    /// <summary>Internal: CHG-233 binds the same parameters for a recalculated row (BackfillGateWriter).</summary>
    internal static void BindGateParameters(NpgsqlCommand cmd, JsonElement root, string loopId, string json)
    {
        cmd.Parameters.AddWithValue("loopId", loopId);
        cmd.Parameters.AddWithValue("windowKind", (object?)GetString(root, "window_kind") ?? "24h");
        AddTimestamp(cmd, "winStart", root, "windowStartMs");
        AddTimestamp(cmd, "winEnd", root, "windowEndMs");
        cmd.Parameters.AddWithValue("samples", GetInt(root, "sample_count"));
        cmd.Parameters.AddWithValue("mae", GetDoubleOrNull(root, "mae"));
        cmd.Parameters.AddWithValue("rmse", GetDoubleOrNull(root, "rmse"));
        cmd.Parameters.AddWithValue("iae", GetDoubleOrNull(root, "iae"));
        cmd.Parameters.AddWithValue("goodErrorPct", GetDoubleOrNull(root, "good_error_pct"));
        cmd.Parameters.AddWithValue("acfPeriodS", GetDoubleOrNull(root, "acf_period_s"));
        cmd.Parameters.AddWithValue("acfRegularity", GetDoubleOrNull(root, "acf_regularity"));
        cmd.Parameters.AddWithValue("effortRatio", GetDoubleOrNull(root, "effort_ratio"));
        cmd.Parameters.AddWithValue("triangularity", GetDoubleOrNull(root, "triangularity"));
        cmd.Parameters.AddWithValue("horchOddness", GetDoubleOrNull(root, "horch_oddness"));
        cmd.Parameters.AddWithValue("phaseArea", GetDoubleOrNull(root, "phase_area_norm_per_cycle"));
        cmd.Parameters.AddWithValue("cornerScore", GetDoubleOrNull(root, "corner_score"));
        cmd.Parameters.AddWithValue("travelPerDay", GetDoubleOrNull(root, "travel_per_day"));
        cmd.Parameters.AddWithValue("reversalsPerHour", GetDoubleOrNull(root, "reversals_per_hour"));
        cmd.Parameters.AddWithValue("harmAmpRatio", GetDoubleOrNull(root, "harmonic_amplitude_ratio"));
        cmd.Parameters.AddWithValue("harmEnergyRatio", GetDoubleOrNull(root, "harmonic_energy_ratio"));
        cmd.Parameters.AddWithValue("diagnosis", (object?)GetString(root, "diagnosis") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("severity", (object?)GetString(root, "severity") ?? DBNull.Value);
        // CHG-066: absent / null confidence is stored NULL (was 0.0, shown as "evidence score 0")
        cmd.Parameters.AddWithValue("confidence", GetDoubleOrNull(root, "confidence"));
        cmd.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = json });
        cmd.Parameters.AddWithValue("source", ResultSource(GetString(root, "purpose"), GetString(root, "calculation_source")));
        AddIdentityParameters(cmd, root);
    }

    /// <summary>
    /// CHG-102 5c: the upsert key is (loop, window kind, window end, source, bundle) and the update overwrites purpose, so a
    /// non-LIVE result under the streaming source "flink" would REPLACE the live verdict of the same window (an on-demand
    /// EVALUATE of the newest 12 h window names exactly that window). Such a row gets its own source; LIVE is untouched.
    /// </summary>
    public static string ResultSource(string? purpose, string? calculationSource)
    {
        var source = string.IsNullOrWhiteSpace(calculationSource) ? "flink" : calculationSource;
        var p = string.IsNullOrWhiteSpace(purpose) ? "LIVE" : purpose.Trim().ToUpperInvariant();
        if (p == "LIVE" || source != "flink") return source;
        return p == "EVALUATE" ? "flink-on-demand-evaluation" : "flink-" + p.ToLowerInvariant().Replace('_', '-');
    }

    /// <summary>v2.5 (1G.3): the run identity every result carries (pre-v2.5 payloads: legacy defaults).</summary>
    private static void AddIdentityParameters(NpgsqlCommand cmd, JsonElement root)
    {
        var ids = root.TryGetProperty("method_run_ids", out var m) && m.ValueKind == JsonValueKind.Object ? m.GetRawText() : "{}";
        cmd.Parameters.Add(new NpgsqlParameter("methodRunIds", NpgsqlDbType.Jsonb) { Value = ids });
        cmd.Parameters.AddWithValue("bundleHash", GetString(root, "bundle_hash") ?? "legacy");
        cmd.Parameters.AddWithValue("contextRevision", GetInt(root, "context_revision"));
        cmd.Parameters.AddWithValue("resultRevision", Math.Max(1, GetInt(root, "result_revision")));
        cmd.Parameters.AddWithValue("purpose", GetString(root, "purpose") ?? "LIVE");
        cmd.Parameters.Add(new NpgsqlParameter("analysisRunId", NpgsqlDbType.Uuid)
            { Value = Guid.TryParse(GetString(root, "analysis_run_id"), out var g) ? g : DBNull.Value });
        cmd.Parameters.AddWithValue("sourceCommit", (object?)GetString(root, "sourceCommit") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("jarSha256", (object?)GetString(root, "jarSha256") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("datasetHash", (object?)GetString(root, "dataset_hash") ?? DBNull.Value);
    }

    // ── Short / long features ────────────────────────────────────────────────

    private async Task<bool> PersistFeatureAsync(string json, bool isLong, CancellationToken ct)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Unparseable {Kind} feature skipped: {Snippet}", isLong ? "long" : "short", Snippet(json));
            return false;
        }

        var loopId = RecordRejectedException.Parse(() => GetString(root, "loop_id") ?? GetString(root, "tagId"));   // N-1: payload reads first
        if (string.IsNullOrWhiteSpace(loopId))
        {
            _logger.LogWarning("{Kind} feature without loop_id skipped: {Snippet}", isLong ? "Long" : "Short", Snippet(json));
            return false;
        }

        // Poison-pill guard — see PersistGateAsync; same NOT NULL partition column.
        if (!RecordRejectedException.Parse(() => HasUsableWindowEnd(root)))
        {
            _logger.LogError("{Kind} feature with missing/invalid windowEndMs skipped (loop {LoopId}): {Snippet}",
                isLong ? "Long" : "Short", loopId, Snippet(json));
            return false;
        }

        string sql = isLong ? Traverse.CplmApi.Data.CplmFeatureUpsertSql.Long : Traverse.CplmApi.Data.CplmFeatureUpsertSql.Short;

        string[] fields = isLong
            ? new[] { "acf_period_s", "acf_regularity", "effort_ratio", "triangularity", "horch_oddness",
                      "corner_score", "travel_per_day", "reversals_per_hour",
                      "harmonic_amplitude_ratio", "harmonic_energy_ratio" }
            // P1-9: sufficient_data rides in the payload (added to the column list
            // below) so a consumer can tell "declined to evaluate" from "measured
            // zero" - previously mae=0 on an unevaluated window drew as perfect control.
            : new[] { "iae", "ise", "mae", "rmse", "good_error_pct", "effort_ratio",
                      "travel_per_day", "reversals_per_hour", "auto_pct", "completeness" };

        // N-1: bind the parameters on an unconnected command first - a malformed field is rejected before any database call
        RecordRejectedException.Parse(() => { using var probe = new NpgsqlCommand(); BindFeatureParameters(probe, root, loopId, json, isLong, fields); });
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        BindFeatureParameters(cmd, root, loopId, json, isLong, fields);
        await cmd.ExecuteNonQueryAsync(ct);

        return true;
    }

    private static void BindFeatureParameters(NpgsqlCommand cmd, JsonElement root, string loopId, string json, bool isLong, string[] fields)
    {
        cmd.Parameters.AddWithValue("loopId", loopId);
        cmd.Parameters.AddWithValue("windowKind", (object?)GetString(root, "window_kind") ?? (isLong ? "24h" : "5m"));
        AddTimestamp(cmd, "winStart", root, "windowStartMs");
        AddTimestamp(cmd, "winEnd", root, "windowEndMs");
        cmd.Parameters.AddWithValue("samples", GetInt(root, "sample_count"));
        for (var i = 0; i < fields.Length; i++)
            cmd.Parameters.AddWithValue($"m{i + 1}", GetDoubleOrNull(root, fields[i]));
        cmd.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = json });
        // P2-7 - gate rows kept calculation_source but feature rows hardcoded
        // "flink", so an A8 recompute overwrote streaming KPI rows in place with
        // no trace, and /gates returned the same windowEnd twice (different
        // sources) while the feature tables could not represent that at all.
        cmd.Parameters.AddWithValue("source", ResultSource(GetString(root, "purpose"), GetString(root, "calculation_source")));
        AddIdentityParameters(cmd, root);
    }

    // ── Self-healing DDL (mirrors database/scripts/30_cplm_analytics_schema.sql) ──

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        var ddl = Traverse.CplmApi.Data.CplmResultSchema.Ddl;

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(ddl, conn);
        await cmd.ExecuteNonQueryAsync(ct);
        _logger.LogInformation("CPLM analytics schema ensured (3 tables, 3 views)");
        // CHG-033: on the plant's partitioned tables, today's partitions must exist before the first insert
        // (a restart after an outage longer than the lookahead); a no-op on the lab's hypertables.
        try
        {
            var r = await Traverse.CplmApi.Services.FeaturePartitions.MaintainOnceAsync(_dataSource, DateTime.UtcNow, _partitions, _logger, ct);
            if (r.Created + r.Relocated > 0)
                _logger.LogInformation("Partitions at startup: {Created} created, {Relocated} row(s) relocated from DEFAULT", r.Created, r.Relocated);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Partition maintenance at startup failed; the maintenance service retries"); }
    }

    // ── JSON helpers ─────────────────────────────────────────────────────────
}
