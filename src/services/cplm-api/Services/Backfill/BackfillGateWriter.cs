using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Data;
using static Traverse.CplmApi.Services.ResultPayloadReader;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.3) - stores one recalculated (purpose BACKFILL) gate result as the official LIVE
/// result of its window, by <see cref="BackfillGateRule"/>, in ONE transaction: find (and lock) the LIVE / flink row,
/// then insert, or copy the old version to analytics.cplm_gate_result_revision and replace the row in place, or skip.
///
/// Single writer: owned by the result consumer (single-member group, one message at a time), the only other writer of
/// analytics.cplm_gate_results. The lock covers the found row only; if a second writer ever appears, take
/// pg_advisory_xact_lock over (loop, kind, window end) before the lookup.
///
/// Failures (CHG-238, replaces fix round 1, I3): a TRANSIENT database error (<see cref="DbErrorClassifier"/>: outage,
/// timeout, deadlock, too many connections) is passed on - the result consumer seeks back and retries the row until it is
/// stored, so an outage loses nothing. A PERMANENT failure is caught per row, logged with the row's identity, counted
/// (<see cref="BackfillGateStats"/>, /health) and returned <see cref="BackfillGateAction.Failed"/> (the offset advances).
/// During shutdown any error is passed on (the offset is then not stored and the message comes again after the restart).
/// A retry is safe: the row is written in one transaction, and a redelivery of the run's own row is skipped by the rule.
///
/// The run mode is read once per run (analysis_run.manifest->>'mode') and cached; a run not registered yet reads as
/// FILL_GAPS and is not cached.
///
/// Task 3.5: once a row is inserted or replaced (committed), its IoTDB KPI history point is queued for the window end
/// (<see cref="IBackfillKpiHistory"/>, written in the background); a skipped or failed row queues none.
///
/// Final-review fixes (CHG-233): a BACKFILL row without analysis_run_id is dropped and counted before any database work
/// (minor a: it would be stored as an unmarked live row); an unchanged row (B-I2) and a row on assumed historian quality
/// that meets a stored row (C-I3) are counted and write nothing. CHG-242: with Cplm:Backfill:AssumedQualityMayReplace on, a
/// row on assumed quality holding more samples than the stored one is replaced through the same path as any replacement
/// (revision copy first, then the in-place update, one transaction).
/// </summary>
public sealed class BackfillGateWriter
{
    private const int CacheLimit = 256;
    private const int SummaryEvery = 500;
    /// <summary>Bound by the live consumer but not written by a replacement (ReplaceInPlace does not name them).</summary>
    private static readonly string[] ReplaceKeeps = { "loopId", "windowKind", "source", "purpose" };
    private readonly ILogger _logger;
    private readonly BackfillGateStats _stats;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ConcurrentDictionary<Guid, string> _modes = new();
    private readonly ConcurrentDictionary<Guid, int[]> _tallies = new();
    private readonly IBackfillKpiHistory? _history;

    /// <param name="history">CHG-233 (Task 3.5): the IoTDB KPI history of a row once it is stored (null = not written).</param>
    /// <param name="assumedQualityMayReplace">CHG-242: Cplm:Backfill:AssumedQualityMayReplace, handed in by the result consumer
    /// (false here = ruling (b); the setting's own default is true).</param>
    public BackfillGateWriter(ILogger logger, BackfillGateStats stats, Func<DateTimeOffset>? utcNow = null, IBackfillKpiHistory? history = null,
        bool assumedQualityMayReplace = false)
    {
        _logger = logger;
        _stats = stats;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _history = history;
        AssumedQualityMayReplace = assumedQualityMayReplace;
    }

    /// <summary>CHG-242: a result on assumed historian quality may replace a stored one when it holds more samples.</summary>
    internal bool AssumedQualityMayReplace { get; }

    /// <summary>Applies the rule to one message (loop id and window end already validated by the consumer). Throws only a
    /// transient database error (CHG-238: the consumer retries the row) or, while <paramref name="ct"/> is cancelled (shutdown),
    /// any error - in both cases the offset is not stored.</summary>
    public Task<BackfillGateAction> PersistAsync(NpgsqlDataSource db, JsonElement root, string loopId, string json, CancellationToken ct)
        => PersistAsync(c => db.OpenConnectionAsync(c), root, loopId, json, ct);

    /// <summary>As above, with the way a connection is opened given (the seam the shutdown tests use).</summary>
    internal async Task<BackfillGateAction> PersistAsync(Func<CancellationToken, ValueTask<NpgsqlConnection>> open, JsonElement root,
        string loopId, string json, CancellationToken ct)
    {
        Guid? runId = Guid.TryParse(GetString(root, "analysis_run_id"), out var g) ? g : null;
        if (runId is null)
        {
            // final-review minor (a): without its run the row would be stored as an unmarked live row (no revision run, never
            // counted by DONE) - dropped and counted, before any database work, as the condition and response writers do
            _logger.LogWarning("Recalculated gate result without analysis_run_id dropped: loop {Loop} {Kind} window ending {End:o}",
                loopId, GetString(root, "window_kind"), WindowEnd(root));
            _stats.On(BackfillGateAction.DroppedNoRun, null);
            Tally(null, BackfillGateAction.DroppedNoRun);
            return BackfillGateAction.DroppedNoRun;
        }
        BackfillGateAction action;
        try
        {
            await using var conn = await open(ct);
            action = await PersistOnceAsync(conn, root, loopId, json, runId, ct);
        }
        // CHG-233 (Task 3.3 re-review): stopping can surface as an I/O or Npgsql error, not only a cancellation; counted
        // Failed it would advance the offset and lose the row - pass it on, the message comes again after the restart
        catch (Exception) when (ct.IsCancellationRequested) { throw; }
        // CHG-238: the database is away or busy - not this row's fault; the consumer seeks back and reads the row again
        catch (Exception ex) when (DbErrorClassifier.IsTransient(ex)) { throw; }
        catch (Exception ex)
        {
            var kind = GetString(root, "window_kind");
            var end = WindowEnd(root);
            _logger.LogError(ex,
                "Recalculated gate result NOT stored (not retried; repeat the recalculation run): loop {Loop} {Kind} window ending {End:o}, run {Run}",
                loopId, kind, end, runId);
            _stats.OnFailed(runId, $"loop {loopId} {kind} window ending {end:o}, run {runId}: {ex.GetType().Name}: {ex.Message}");
            Tally(runId, BackfillGateAction.Failed);
            return BackfillGateAction.Failed;
        }
        _stats.On(action, runId);
        Tally(runId, action);
        // CHG-233 (Task 3.5): KPI history follows the stored row only (after the commit; queued, never blocks, never throws)
        if (_history is not null && BackfillGateRule.Stored(action)) _history.Enqueue(root, loopId);
        return action;
    }

    private async Task<BackfillGateAction> PersistOnceAsync(NpgsqlConnection conn, JsonElement root, string loopId, string json,
        Guid? runId, CancellationToken ct)
    {
        var mode = await ModeAsync(conn, runId, ct);
        var samples = GetInt(root, "sample_count");
        var jobHash = GetString(root, "bundle_hash") ?? "legacy";   // as BindGateParameters binds it
        var payload = BackfillGateRule.StampPayload(json, _utcNow());

        await using var tx = await conn.BeginTransactionAsync(ct);
        var stored = await FindLiveAsync(conn, tx, root, loopId, ct);
        var held = stored is not null && stored.BundleHash != jobHash
                   && await HashHeldAsync(conn, tx, root, loopId, jobHash, stored.Id, ct);
        var action = BackfillGateRule.Decide(stored, samples, mode, runId, held, BackfillGateRule.FingerprintOf(root),
            BackfillGateRule.QualityAssumed(root), AssumedQualityMayReplace);
        if (action == BackfillGateAction.Insert)
        {
            await using var insert = GateCommand(BackfillGateSql.InsertLive, conn, tx, root, loopId, payload);
            if (await insert.ExecuteNonQueryAsync(ct) == 0) action = BackfillGateAction.Skip;
        }
        var replaced = action != BackfillGateAction.Replace || await ReplaceAsync(conn, tx, root, loopId, payload, stored!, runId, ct);
        if (replaced) await tx.CommitAsync(ct);
        else
        {
            // the locked row did not take it (cannot happen under the lock): no revision without a replacement
            await tx.RollbackAsync(ct);
            action = BackfillGateAction.Skip;
        }
        if (!BackfillGateRule.Stored(action))
            _logger.LogDebug("Backfill result kept out ({Action}): loop {Loop} {Kind} window ending {End}; stored {Diagnosis} with {Stored} samples (run {StoredRun}, hash {StoredHash}), new {New} samples, hash {JobHash} held by another row {Held}, mode {Mode}",
                action, loopId, GetString(root, "window_kind"), stored?.WindowEnd, stored?.Diagnosis, stored?.SampleCount, stored?.AnalysisRunId,
                stored?.BundleHash, samples, jobHash, held, mode);
        return action;
    }

    /// <summary>Copy the old version, then replace the found row; false (caller rolls back) unless each touched exactly one row.</summary>
    private static async Task<bool> ReplaceAsync(NpgsqlConnection conn, NpgsqlTransaction tx, JsonElement root, string loopId,
        string payload, StoredLiveGate stored, Guid? runId, CancellationToken ct)
    {
        await using (var copy = new NpgsqlCommand(BackfillGateSql.CopyToRevision, conn, tx))
        {
            copy.Parameters.AddWithValue("id", stored.Id);
            copy.Parameters.AddWithValue("winEnd", stored.WindowEnd);
            copy.Parameters.Add(new NpgsqlParameter("analysisRunId", NpgsqlDbType.Uuid) { Value = (object?)runId ?? DBNull.Value });
            if (await copy.ExecuteNonQueryAsync(ct) != 1) return false;
        }
        await using var replace = GateCommand(BackfillGateSql.ReplaceInPlace, conn, tx, root, loopId, payload);
        foreach (var kept in ReplaceKeeps) replace.Parameters.RemoveAt(kept);   // the key, purpose and source stay
        replace.Parameters.AddWithValue("id", stored.Id);
        return await replace.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// Decision 2: replaced results are kept on record <see cref="BackfillGateRule.RevisionRetentionDays"/> days. Run by the
    /// gate-result retention pass (FeaturePartitionMaintenance), batched. A database without the table (72_ / cpm-24 not
    /// applied yet) deletes nothing.
    /// </summary>
    public static async Task<int> PruneRevisionsAsync(NpgsqlDataSource db, DateTime utcNow, CancellationToken ct, int batchSize = 5_000)
    {
        var now = utcNow.Kind == DateTimeKind.Utc ? utcNow : DateTime.SpecifyKind(utcNow.ToUniversalTime(), DateTimeKind.Utc);
        var cutoff = now.AddDays(-BackfillGateRule.RevisionRetentionDays);
        var size = Math.Max(1, batchSize);
        var total = 0;
        try
        {
            await using var conn = await db.OpenConnectionAsync(ct);
            int n;
            do
            {
                await using var cmd = new NpgsqlCommand(BackfillGateSql.PruneRevisions, conn) { CommandTimeout = 300 };
                cmd.Parameters.AddWithValue("cutoff", cutoff);
                cmd.Parameters.AddWithValue("batch", size);
                n = await cmd.ExecuteNonQueryAsync(ct);
                total += n;
            } while (n == size);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable) { }
        return total;
    }

    private async Task<string> ModeAsync(NpgsqlConnection conn, Guid? runId, CancellationToken ct)
    {
        if (runId is not { } id) return BackfillGateRule.FillGaps;
        if (_modes.TryGetValue(id, out var cached)) return cached;
        await using var cmd = new NpgsqlCommand(BackfillGateSql.RunMode, conn);
        cmd.Parameters.AddWithValue("id", id);
        if (await cmd.ExecuteScalarAsync(ct) is not string raw) return BackfillGateRule.FillGaps;
        var mode = BackfillGateRule.NormalizeMode(raw);
        if (_modes.Count >= CacheLimit) _modes.Clear();
        _modes[id] = mode;
        return mode;
    }

    private static async Task<StoredLiveGate?> FindLiveAsync(NpgsqlConnection conn, NpgsqlTransaction tx, JsonElement root, string loopId, CancellationToken ct)
    {
        await using var cmd = WindowCommand(BackfillGateSql.FindLive, conn, tx, root, loopId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new StoredLiveGate(r.GetInt64(0), r.GetDateTime(1), r.IsDBNull(2) ? null : r.GetString(2),
            r.GetInt32(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetGuid(5))
            { Gates = BackfillGateRule.CanonicalGates(r.IsDBNull(6) ? null : r.GetString(6)) };
    }

    private static async Task<bool> HashHeldAsync(NpgsqlConnection conn, NpgsqlTransaction tx, JsonElement root, string loopId,
        string jobHash, long id, CancellationToken ct)
    {
        await using var cmd = WindowCommand(BackfillGateSql.HashHeldByAnotherRow, conn, tx, root, loopId);
        cmd.Parameters.AddWithValue("bundleHash", jobHash);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    /// <summary>A statement over the message's window: loopId, windowKind (default 24h, as the live binder), winEnd.</summary>
    private static NpgsqlCommand WindowCommand(string sql, NpgsqlConnection conn, NpgsqlTransaction tx, JsonElement root, string loopId)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("loopId", loopId);
        cmd.Parameters.AddWithValue("windowKind", (object?)GetString(root, "window_kind") ?? "24h");
        AddTimestamp(cmd, "winEnd", root, "windowEndMs");
        return cmd;
    }

    /// <summary>The live consumer's parameters for this message, mapped onto the live row: source flink, purpose LIVE.</summary>
    private static NpgsqlCommand GateCommand(string sql, NpgsqlConnection conn, NpgsqlTransaction tx, JsonElement root, string loopId, string payload)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        CplmResultConsumerService.BindGateParameters(cmd, root, loopId, payload);
        cmd.Parameters["source"].Value = "flink";
        cmd.Parameters["purpose"].Value = "LIVE";
        return cmd;
    }

    private static DateTime? WindowEnd(JsonElement root) =>
        root.TryGetProperty("windowEndMs", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var ms) && ms > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;

    /// <summary>The per-run log line: on the run's first row and every 500th (the totals are in /health).</summary>
    private void Tally(Guid? runId, BackfillGateAction action)
    {
        var key = runId ?? Guid.Empty;
        if (!_tallies.ContainsKey(key) && _tallies.Count >= CacheLimit) _tallies.Clear();
        var t = _tallies.GetOrAdd(key, _ => new int[Enum.GetValues<BackfillGateAction>().Length]);
        t[(int)action]++;
        var total = t.Sum();
        if (total == 1 || total % SummaryEvery == 0)
            _logger.LogInformation("Backfill results of run {Run}: {Inserted} inserted, {Replaced} replaced, {Unchanged} unchanged, {Skipped} skipped, {AssumedQuality} kept out on assumed quality, {NoRun} without a run, {Failed} failed",
                key, t[(int)BackfillGateAction.Insert], t[(int)BackfillGateAction.Replace], t[(int)BackfillGateAction.Unchanged],
                t[(int)BackfillGateAction.Skip], t[(int)BackfillGateAction.KeptAssumedQuality], t[(int)BackfillGateAction.DroppedNoRun],
                t[(int)BackfillGateAction.Failed]);
    }
}
