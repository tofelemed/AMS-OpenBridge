using System.Text.Json;
using Dapper;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Data;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>CHG-235 (Tasks 4.1 / 4.1b) - the traverse_cplm side of the episode rebuild (statements in Data/BackfillEpisodeSql.cs).</summary>
public sealed class BackfillEpisodeStore : IBackfillEpisodeStore
{
    private readonly NpgsqlDataSource _db;
    private readonly ILogger<BackfillEpisodeStore> _logger;

    public BackfillEpisodeStore([FromKeyedServices("cplm")] NpgsqlDataSource db, ILogger<BackfillEpisodeStore> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task MarkPendingAsync(Guid backfillId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(BackfillEpisodeSql.MarkPending, new { id = backfillId.ToString() }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<BackfillEpisodeWork>> PendingAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var runs = new List<BackfillRunRow>();
        foreach (var r in await conn.QueryAsync(new CommandDefinition(BackfillEpisodeSql.Pending, cancellationToken: ct)))
        {
            Guid id = r.analysis_run_id;
            string state = r.state, manifest = r.manifest;
            string? job = r.flink_job_id, error = r.error;
            DateTime created = r.created_at;
            if (BackfillRecalcStore.ParseRun(id, state, job, created, error, manifest) is { } run) runs.Add(run);
            else _logger.LogWarning("BACKFILL analysis run {Run} waits for its episode rebuild but has no readable backfill manifest", id);
        }
        return runs.GroupBy(r => r.Info.BackfillId)
            .Select(g => new BackfillEpisodeWork(g.Key, g.First().Info.Mode, g.Select(r => r.AnalysisRunId).ToList(),
                g.First().FirstMarkMs, g.First().LastMarkMs))
            .ToList();
    }

    public async Task MarkRebuiltAsync(Guid backfillId, string state, BackfillEpisodeOutcome outcome, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(BackfillEpisodeSql.MarkRebuilt, new
        {
            id = backfillId.ToString(), state, created = outcome.Created, extended = outcome.Extended, closed = outcome.Closed,
            left = outcome.Left, deleted = outcome.Deleted, kept = outcome.KeptUserActions,
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<RecalculatedSeries>> RecalculatedSeriesAsync(IReadOnlyList<Guid> runIds, long firstMarkMs, long lastMarkMs, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync(new CommandDefinition(BackfillEpisodeSql.RecalculatedSeries,
            new { ids = runIds.ToArray(), first = Utc(firstMarkMs), last = Utc(lastMarkMs) }, cancellationToken: ct, commandTimeout: 120));
        return rows.Select(r => new RecalculatedSeries((string)r.loop_id, (string)r.window_kind, AsUtc((DateTime)r.first_end))).ToList();
    }

    public async Task<IReadOnlyList<StoredEpisode>> EpisodesAsync(string loopId, string windowKind, DateTime closedFrom, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync(new CommandDefinition(BackfillEpisodeSql.Episodes,
            new { loopId, windowKind, from = closedFrom }, cancellationToken: ct));
        return rows.Select(r => new StoredEpisode((long)r.id,
            // as CplmEventFrameService.ReadOpenAsync reads a frame
            new FrameState((string)r.family, AsUtc((DateTime)r.opened_at), AsUtc((DateTime?)r.closed_at), (string)r.peak_diagnosis,
                (double)r.peak_confidence, (string?)r.last_diagnosis, (double?)r.last_confidence, (string?)r.severity, (int)r.window_count,
                (string?)r.availability_state ?? "OBSERVED", (string?)r.condition_state ?? "OPEN", (long?)r.qualified_support_ms ?? 0,
                AsUtc((DateTime?)r.support_until), (int?)r.result_revision ?? 1, (string?)r.close_reason,
                (string?)r.candidate_family, (int?)r.candidate_windows ?? 0,
                PairStamp.FromColumns((Guid?)r.structure_id, (string?)r.pair_cause, (string?)r.cause_loop_id,
                    (string[]?)r.affected_loop_ids, (string?)r.partner_loop_id),   // CHG-343
                (string?)r.linked_loop_id,    // CHG-422
                AsUtc((DateTime?)r.counted_until)),   // CHG-456
            (string?)r.calculation_version, (string?)r.dynamics_profile_version, (bool)r.has_actions, AsUtc((DateTime?)r.last_action_at))).ToList();
    }

    public async Task<IReadOnlyList<EpisodeVerdictRow>> VerdictsAsync(string loopId, string windowKind, DateTime from, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<(DateTime WindowEnd, string Verdict)>(new CommandDefinition(BackfillEpisodeSql.Verdicts,
            new { loopId, windowKind, from }, cancellationToken: ct, commandTimeout: 120));
        var verdicts = new List<EpisodeVerdictRow>();
        foreach (var row in rows)
        {
            using var doc = JsonDocument.Parse(row.Verdict);
            // the live parser's own mapping and filter (no second copy): a recalculated row's payload says BACKFILL
            if (CplmEventFrameService.ToVerdict(doc.RootElement) is { } v)
                verdicts.Add(new EpisodeVerdictRow(v, CplmEventFrameService.IsLiveVerdict(doc.RootElement)));
        }
        return verdicts;
    }

    public async Task ApplyAsync(string loopId, string windowKind, BackfillEpisodePlan plan, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (plan.Deletes.Count > 0) await LockAndRecheckAsync(conn, tx, loopId, windowKind, plan.Deletes, ct);
        // in the plan's order (deletes, closes, the episodes that stay open, then the new rows, closed ones first): at no point
        // are two episodes of one family open (uq_cplm_event_frames_open). Any write that misses rolls the whole loop back.
        foreach (var w in plan.Writes())
        {
            switch (w.Kind)
            {
                case EpisodeWriteKind.Delete:
                    if (await conn.ExecuteAsync(new CommandDefinition(BackfillEpisodeSql.Delete, new { id = w.Id, loopId, windowKind }, tx, cancellationToken: ct)) != 1)
                        throw new InvalidOperationException($"episode {w.Id} of {loopId} ({windowKind}) has user actions now, or is gone; nothing written");
                    break;
                case EpisodeWriteKind.Update:
                    if (await conn.ExecuteAsync(new CommandDefinition(BackfillEpisodeSql.Update, Args(loopId, windowKind, w.Target!, w.Id), tx, cancellationToken: ct)) != 1)
                        throw new InvalidOperationException($"episode {w.Id} of {loopId} ({windowKind}) was not found as read; nothing written");
                    break;
                default:
                    await conn.ExecuteScalarAsync<long>(new CommandDefinition(BackfillEpisodeSql.Insert, Args(loopId, windowKind, w.Target!, 0), tx, cancellationToken: ct));
                    break;
            }
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>CHG-235 (Task 4.1b fix 1): before any write, lock the episodes to delete in their own statement
    /// (BackfillEpisodeSql.LockForDelete: waits for a loop note being linked to one of them right now), then re-check their user
    /// actions in a fresh statement that sees what committed meanwhile, links included. One acted on rolls the loop back and the
    /// next pass keeps it; a link saved after the lock fails visibly in its own foreign-key check instead of being unlinked.</summary>
    private static async Task LockAndRecheckAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string loopId, string windowKind,
        IReadOnlyList<StoredEpisode> deletes, CancellationToken ct)
    {
        var ids = deletes.Select(d => d.Id).ToArray();
        await conn.QueryAsync<long>(new CommandDefinition(BackfillEpisodeSql.LockForDelete, new { ids, loopId, windowKind }, tx, cancellationToken: ct));
        var acted = (await conn.QueryAsync<long>(new CommandDefinition(BackfillEpisodeSql.ActedOn, new { ids }, tx, cancellationToken: ct))).ToList();
        if (acted.Count > 0)
            throw new InvalidOperationException($"episode(s) {string.Join(", ", acted)} of {loopId} ({windowKind}) gained user actions since they were read; nothing written, the next pass keeps them");
    }

    private static object Args(string loopId, string windowKind, ReplayedEpisode e, long id)
    {
        var f = e.State;
        return new
        {
            id, loopId, windowKind, family = f.Family, openedAt = f.OpenedAt, closedAt = f.ClosedAt, peak = f.PeakDiagnosis,
            peakConfidence = f.PeakConfidence, last = f.LastDiagnosis, lastConfidence = f.LastConfidence, severity = f.Severity,
            windowCount = f.WindowCount, availability = f.AvailabilityState, condition = f.ConditionState, supportMs = f.QualifiedSupportMs,
            supportUntil = f.SupportUntil, revision = f.ResultRevision, closeReason = f.CloseReason, candidateFamily = f.CandidateFamily,
            candidateWindows = f.CandidateWindows, calcVersion = e.CalculationVersion, profileVersion = e.DynamicsProfileVersion,
            // CHG-343: the replayed pair stamp (null for a standalone episode, as stored)
            structureId = f.Pair?.StructureId, pairCause = f.Pair?.Cause, causeLoopId = f.Pair?.CauseLoopId,
            affectedLoopIds = f.Pair?.AffectedLoopIds, partnerLoopId = f.Pair?.PartnerLoopId,
            linkedLoopId = f.LinkedLoopId,   // CHG-422
            countedUntil = f.CountedUntil,   // CHG-456
        };
    }

    private static DateTime Utc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
    private static DateTime AsUtc(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc);
    private static DateTime? AsUtc(DateTime? t) => t is { } v ? AsUtc(v) : null;
}
