using Npgsql;

namespace Traverse.CplmApi.Services;

/// <summary>
/// GET /health - liveness plus the one dependency that must never be wrong (moved out of Program.cs by CHG-238 so it can be
/// tested). P3-11: it also surfaces every Kafka consumer. A stalled or missing consumer makes the status "Degraded" but still
/// HTTP 200 - the container healthcheck must not restart-loop the read API because Kafka wobbled; 503 stays DB-only.
///
/// CHG-238 fix round 1:
/// <list type="bullet">
/// <item>Review I-1: the consumers block is in-memory state only, so it is built BEFORE the database probe and sent in every
/// answer - including the 503 of a real Postgres outage, exactly when an operator needs to see which consumers wait, since
/// when, at which attempt, and that nothing was skipped.</item>
/// <item>Review M-5: a consumer waiting for the database does NOT make the status Degraded (consumers.waitingForDatabase and
/// each consumer's database block say it). The compose healthcheck greps the body for "Healthy" and the runbook reads the
/// container health; the API still serves reads during a partial fault (a full disk, lock or statement timeouts), so a wait
/// alone must not mark cplm-api dead. A full outage is still 503 "Unhealthy": then the API cannot serve either. The gateway
/// only passes /health through (/gw/upstreams/cplm-api/health) and trips on transport failures, never on a status code.</item>
/// </list>
/// </summary>
public static class HealthReport
{
    /// <summary>The HTTP status and the JSON body (Program.cs writes it with Results.Json).</summary>
    public sealed record Response(int StatusCode, object Body);

    public static async Task<Response> BuildAsync(NpgsqlDataSource ds, ConsumerHeartbeat beats, SingleMemberGuard guard,
        IServiceProvider sp, bool consumersEnabled, CancellationToken ct = default)
    {
        // review I-1: built first (no database call), so even the outage's 503 carries it
        var (consumers, degraded) = Consumers(beats, guard, sp, consumersEnabled);
        var backfill = await BackfillPartAsync(sp, queryDatabase: false, ct);   // in-process state only until the probe below passes
        string? db;
        try
        {
            await using var conn = await ds.OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            // Not SELECT 1: prove we are in the RIGHT database, not just A database.
            cmd.CommandText = "SELECT current_database()";
            db = (string?)await cmd.ExecuteScalarAsync(ct);
        }
        catch (Exception ex)
        {
            return new(503, new { status = "Unhealthy", error = ex.Message, consumers, backfill });
        }
        if (db != "traverse_cplm")
            return new(503, new { status = "Unhealthy", error = $"connected to '{db}', expected traverse_cplm", consumers, backfill });
        // the database answered: the recalculation part may use its one cached query
        backfill = await BackfillPartAsync(sp, queryDatabase: true, ct);
        return new(200, new { status = degraded ? "Degraded" : "Healthy", database = db, consumers, backfill });
    }

    /// <summary>
    /// CHG-233 (Task 6.1f) - the backfill part: the recalculation (queue, active, last finished, monitor; its one query is
    /// cached 15 s with a 2 s timeout, see <see cref="BackfillRecalcHealth"/>), the backfill counters and the evidence archive's
    /// recalculated-set pass. Never throws and never changes the HTTP status; a part whose service is not registered is null.
    /// </summary>
    internal static async Task<object> BackfillPartAsync(IServiceProvider sp, bool queryDatabase, CancellationToken ct)
    {
        var gate = sp.GetService<Backfill.BackfillGateStats>();
        var drops = sp.GetService<Backfill.BackfillTopicDrops>()?.Snapshot();
        var archive = sp.GetService<EvidenceArchiveStats>();
        return new
        {
            recalculation = sp.GetService<Backfill.BackfillRecalcHealth>() is { } r ? await r.SnapshotAsync(queryDatabase, ct) : null,
            counters = new
            {
                gateRowsDroppedNoRun = gate?.DroppedNoRun, unchangedSkipped = gate?.Unchanged, revisionsWritten = gate?.Replaced,
                topicGuardDrops = drops?.Values.Sum(d => d.LiveOnBackfillDropped + d.BackfillOnLiveDropped)
            },
            evidenceArchive = new { probedLastPass = archive?.BackfillProbedLastPass, waitingSets = archive?.BackfillWaitingSets }
        };
    }

    /// <summary>The consumers block - in-memory state only, no database call.</summary>
    internal static (object Consumers, bool Degraded) Consumers(ConsumerHeartbeat beats, SingleMemberGuard guard, IServiceProvider sp,
        bool consumersEnabled)
    {
        (string State, string? Phase, double? AgeSeconds) ConsumerState(string name)
        {
            if (!consumersEnabled) return ("DISABLED_BY_CONFIG", null, null);
            var b = beats.Get(name);
            if (b == null) return ("NEVER_STARTED", null, null);
            var age = (DateTimeOffset.UtcNow - b.Value.At).TotalSeconds;
            // Poll cycle is 500 ms; 60 s of silence means the loop is wedged.
            return (age > 60 ? "STALLED" : "RUNNING", b.Value.Phase, Math.Round(age, 1));
        }

        // CHG-238: a consumer waiting for the database (state, attempt, since, last error) and its retried / skipped records
        var retries = sp.GetService<ConsumerRetryStats>();
        object? DatabaseOf(string name) => retries?.Snapshot(name);
        // v2.5 (1G.3, NR-058): projection lag per consumer (persist time - record timestamp).
        object? LagOf(string name) { var l = beats.Lag(name); return l is null ? null : new { lastMs = l.Value.Last, maxMsThisMinute = l.Value.MaxThisMinute }; }
        object Plain(string name, bool lag = false)
        {
            var s = ConsumerState(name);
            return new { state = s.State, phase = s.Phase, heartbeatAgeSeconds = s.AgeSeconds, projectionLag = lag ? LagOf(name) : null,
                database = DatabaseOf(name) };
        }

        var r = ConsumerState("results");
        var f = ConsumerState("frames");
        var khName = Traverse.CplmApi.BackgroundServices.KpiHistoryConsumerService.HeartbeatName;
        var kh = ConsumerState(khName);
        var khStats = sp.GetService<Traverse.CplmApi.BackgroundServices.KpiHistoryStats>();
        // CHG-233: recalculated gate results this process stored, skipped or could not store (failed = lost, repeat the run)
        var bf = sp.GetService<Backfill.BackfillGateStats>();
        var bh = sp.GetService<Backfill.BackfillKpiHistory>();
        var results = new
        {
            state = r.State, phase = r.Phase, heartbeatAgeSeconds = r.AgeSeconds, projectionLag = LagOf("results"),
            database = DatabaseOf("results"),
            backfill = bf is null ? null : new
            {
                inserted = bf.Inserted, replaced = bf.Replaced, skipped = bf.Skipped, failed = bf.Failed,
                // final review: unchanged (B-I2), kept out on assumed quality (C-I3), dropped without a run id (minor a)
                unchanged = bf.Unchanged, keptAssumedQuality = bf.KeptAssumedQuality, droppedNoRun = bf.DroppedNoRun,
                lastRunId = bf.LastRunId, lastFailureUtc = bf.LastFailureUtc, lastFailure = bf.LastFailure,
                // CHG-233 (Task 3.5): their IoTDB KPI history points (failed = IoTDB keeps the earlier point; not retried)
                historyWritten = bf.HistoryWritten, historyFailed = bf.HistoryFailed, historyQueued = bh?.Queued,
                historyPausedUntil = bh is { } h && h.PausedUntil > DateTimeOffset.UtcNow ? h.PausedUntil : (DateTimeOffset?)null,
                lastHistoryFailureUtc = bf.LastHistoryFailureUtc, lastHistoryFailure = bf.LastHistoryFailure
            }
        };
        // CHG-102: KPI history is IoTDB's only long-term copy - surface writes, rejects and outages.
        var kpiHistory = new
        {
            state = kh.State, phase = kh.Phase, heartbeatAgeSeconds = kh.AgeSeconds, projectionLag = LagOf(khName),
            written = khStats?.Written, rejected = khStats?.Rejected, skipped = khStats?.Skipped,
            lastWriteUtc = khStats?.LastWriteUtc, iotdbUnavailableSinceUtc = khStats?.UnavailableSinceUtc
        };
        // STR-06: a partition split means another member is persisting half the
        // windows. The heartbeat cannot see this — both members look "RUNNING".
        // Review M-5: a consumer waiting for the database is NOT a reason - see the class summary.
        var degraded = r.State is "STALLED" or "NEVER_STARTED"
                    || f.State is "STALLED" or "NEVER_STARTED"
                    || guard.SplitDetected;
        var consumers = new
        {
            enabled = consumersEnabled,
            // CHG-238: true while any consumer holds a record waiting for the database (each one's database block says which)
            waitingForDatabase = retries?.AnyWaiting ?? false,
            results,
            frames = Plain("frames"),
            evidence = Plain("evidence", lag: true),
            health = Plain("health", lag: true),
            response = Plain("response", lag: true),
            conditions = Plain("conditions"),
            configAcks = Plain("config-acks"),
            evaluationStatus = Plain("evaluation-status"),
            kpiHistory,
            evidenceArchive = EvidenceArchive(sp),
            // CHG-235 (final review, minor 8): misplaced records dropped by the condition / response topic guards
            backfillTopicDrops = sp.GetService<Backfill.BackfillTopicDrops>()?.Snapshot(),
            groupSplitDetected = guard.SplitDetected,
            groupSplitDetail = guard.SplitDetail
        };
        return (consumers, degraded);
    }

    /// <summary>CHG-102 Phase 5b: the boundary archive (behind / lost-to-sweep) and the trace references (archive and read side).</summary>
    private static object EvidenceArchive(IServiceProvider sp)
    {
        var ea = sp.GetService<EvidenceArchiveStats>();
        var tr = sp.GetService<EvidenceTraceReadStats>();
        var traceOpts = sp.GetService<Microsoft.Extensions.Options.IOptions<EvidenceArchiveOptions>>()?.Value;
        var traces = new
        {
            enabled = traceOpts?.TraceReferencesFor(sp.GetService<Microsoft.Extensions.Options.IOptions<IotDbWriteOptions>>()?.Value.IsLayoutV2 ?? false),
            setting = traceOpts?.TraceReferences?.ToString() ?? "auto (on with IotDb:Layout v2)", historianRetentionDays = traceOpts?.HistorianRetentionDays,
            referencedColumns = ea?.Traces.ReferencedColumns, referencedArtifacts = ea?.Traces.ReferencedArtifacts,
            bytesSaved = ea?.Traces.BytesSaved, inlineByReason = ea?.Traces.InlineByReason,
            rebuilt = tr?.Rebuilt, rebuildCacheHits = tr?.CacheHits, rebuildFailuresByReason = tr?.FailuresByReason,
            lastRebuildFailure = tr?.LastFailure
        };
        return ea is null ? new { traces } : new
        {
            enabled = ea.Enabled, installed = ea.Installed, lastPassUtc = ea.LastPassUtc, pendingSets = ea.PendingSets, behind = ea.Behind,
            archivedSets = ea.ArchivedSets, archivedArtifacts = ea.ArchivedArtifacts, missingArtifacts = ea.MissingArtifacts,
            lateArtifacts = ea.LateArtifacts, lostToSweep = ea.LostToSweep, packBytes = ea.PackBytes, sourceBytes = ea.SourceBytes,
            archiveBytes = ea.ArchiveBytes, lastError = ea.LastError, traces,
            backfillAdded = ea.BackfillAdded, backfillReplaced = ea.BackfillReplaced   // CHG-233: recalculated sets
        };
    }
}
