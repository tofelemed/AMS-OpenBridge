using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-235 (data-gap backfill, Task 4.2 Part B) - stores one System Response event the bounded recalculation captured over
/// a gap (purpose BACKFILL), by <see cref="BackfillResponseRule"/>, in ONE transaction: lock the stored events of the loop
/// that share its id or overlap its span, then insert it, or delete the gap-censored events it replaces (with their
/// quantities and their RESPONSE charts, as the retention purge removes an event) and insert it, or skip.
///
/// The event is stored as purpose LIVE with its analysis_run_id, as recalculated gate results are (CHG-233): the System
/// Response page lists LIVE events, and the run id marks the event recalculated. Its stored result keeps the record as
/// received (purpose BACKFILL inside) plus <c>recalculated_at</c> and <c>replaced_events</c>. The response store keeps no
/// history table for events, so a replaced event is recorded there and in the log (one Information line each); no
/// schema change. Its model (if the job produced one) goes through the store's normal model rules: a CANDIDATE /
/// VALIDATED row for review, never overwriting a review decision; it is dated by the event end (created_at, coordinator
/// ruling 2), so the readers that pick the newest model sort it by data time.
///
/// Single writer: called by the response consumer (single-member group, one record at a time). Errors are passed on, exactly
/// like a live event's; CHG-238: the consumer retries a transient one (seek back) and skips a permanent one, which is also
/// logged here with the event's identity. A retry is safe: one transaction, and the run's own event is skipped.
/// </summary>
public sealed class BackfillResponseWriter
{
    private const int CacheLimit = 256;
    private const int SummaryEvery = 100;
    private readonly ILogger _logger;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ConcurrentDictionary<Guid, int[]> _tallies = new();
    private readonly RowsWriter _writeRows;

    /// <summary>Writes the event row and its quantities in the open transaction; false = the row was not written.</summary>
    internal delegate Task<bool> RowsWriter(NpgsqlConnection conn, NpgsqlTransaction tx, JsonElement root, string result, Guid eventId,
        Guid methodRunId, string purpose, CancellationToken ct, long? modelCreatedAtMs);

    /// <param name="writeRows">The seam the final-review minor 7 test uses (default: ResponseResultStore.WriteRowsAsync).</param>
    public BackfillResponseWriter(ILogger logger, Func<DateTimeOffset>? utcNow = null) : this(logger, utcNow, null) { }

    internal BackfillResponseWriter(ILogger logger, Func<DateTimeOffset>? utcNow, RowsWriter? writeRows)
    {
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _writeRows = writeRows ?? ResponseResultStore.WriteRowsAsync;
    }

    /// <summary>The stored events of the loop that have the new event's id or overlap its span (bounded below by the longest
    /// capture), locked; <c>reviewed</c> = a model created from the event carries a review decision.</summary>
    internal const string FindSql = """
        SELECT e.event_id, e.method_run_id, e.t0_ms, e.t_end_ms, e.capture_state, e.censor_reason, e.analysis_run_id,
               EXISTS (SELECT 1 FROM analytics.system_model s
                       WHERE s.created_from_event = e.event_id
                         AND (s.revision > 1 OR s.reviewed_at IS NOT NULL OR s.model_state = 'ACTIVE_BASELINE')) AS reviewed
        FROM analytics.response_event e
        WHERE e.event_id = @eventId
           OR (lower(e.loop_id) = lower(@loopId)
               AND e.t0_ms <= @tEnd AND e.t0_ms >= @t0 - @maxSpan
               AND COALESCE(e.t_end_ms, e.t0_ms) >= @t0)
        ORDER BY e.t0_ms
        FOR UPDATE OF e
        """;

    /// <summary>A replaced event goes with its quantities and its RESPONSE-class charts (chunks cascade; a pinned chart stays),
    /// as <see cref="ResponseRetention.PurgeAsync"/> removes an event.</summary>
    internal const string DeleteSql = """
        DELETE FROM analytics.response_metric WHERE method_run_id = @methodRun;
        DELETE FROM analytics.evidence_manifest WHERE method_run_id = @methodRun AND retention_class = 'RESPONSE' AND pinned = FALSE;
        DELETE FROM analytics.response_event WHERE event_id = @eventId;
        """;

    /// <summary>
    /// What was done with the record (Insert, Replace or Skip); the caller has validated event_id and method_run_id. A record
    /// without analysis_run_id is skipped before any connection is opened.
    /// </summary>
    public async Task<BackfillResponseAction> PersistAsync(NpgsqlDataSource db, JsonElement root, string json, Guid eventId,
        Guid methodRunId, CancellationToken ct)
    {
        var loopId = Str(root, "loop_id") ?? "";
        if (BackfillResponseRule.RunIdOf(Str(root, "analysis_run_id")) is not { } runId)
        {
            _logger.LogWarning("Recalculated response event without analysis_run_id skipped: loop {Loop}, event {Event}", loopId, eventId);
            Tally(Guid.Empty, BackfillResponseAction.Skip);
            return BackfillResponseAction.Skip;
        }
        var incoming = BackfillResponseRule.Incoming(root, eventId, methodRunId, runId);
        try
        {
            await using var conn = await db.OpenConnectionAsync(ct);
            var decision = await PersistOnceAsync(conn, root, json, loopId, incoming, ct);
            Tally(runId, decision.Action);
            return decision.Action;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !DbErrorClassifier.IsTransient(ex))   // CHG-238: transient = retried
        {
            _logger.LogError(ex, "Recalculated response event NOT stored: loop {Loop}, event {Event} starting {T0}, run {Run}",
                loopId, eventId, DateTimeOffset.FromUnixTimeMilliseconds(incoming.T0Ms), runId);
            throw;
        }
    }

    private async Task<BackfillResponseDecision> PersistOnceAsync(NpgsqlConnection conn, JsonElement root, string json, string loopId,
        IncomingResponseEvent incoming, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        var stored = await FindAsync(conn, tx, loopId, incoming, ct);
        var decision = BackfillResponseRule.Decide(incoming, stored);
        if (decision.Action == BackfillResponseAction.Skip)
        {
            await tx.RollbackAsync(ct);
            _logger.LogDebug("Recalculated response event kept out: loop {Loop}, event {Event} starting {T0}, run {Run}: {Reason}",
                loopId, incoming.EventId, DateTimeOffset.FromUnixTimeMilliseconds(incoming.T0Ms), incoming.RunId, decision.Reason);
            return decision;
        }
        foreach (var old in decision.Replaced)
        {
            await using var delete = new NpgsqlCommand(DeleteSql, conn, tx);
            delete.Parameters.AddWithValue("methodRun", old.MethodRunId);
            delete.Parameters.AddWithValue("eventId", old.EventId);
            await delete.ExecuteNonQueryAsync(ct);
        }
        var payload = BackfillResponseRule.StampPayload(json, _utcNow(), decision.Replaced);
        // the guard never applies here (this record carries a run id), so the row is written. Its model (if any) is dated by
        // the event end (coordinator ruling 2), so the model readers sort it by data time, never as "the newest"
        if (!await _writeRows(conn, tx, root, payload, incoming.EventId, incoming.MethodRunId, "LIVE", ct,
                BackfillResponseRule.ModelDataTimeMs(incoming)))
        {
            // final-review minor 7: never commit the deletes of the replaced events without the new event
            await tx.RollbackAsync(ct);
            _logger.LogWarning("Recalculated response event NOT stored (the event row was not written; nothing replaced): loop {Loop}, event {Event} starting {T0}, run {Run}",
                loopId, incoming.EventId, DateTimeOffset.FromUnixTimeMilliseconds(incoming.T0Ms), incoming.RunId);
            return BackfillResponseRule.NotWritten(decision);
        }
        await tx.CommitAsync(ct);
        // the record of each replaced event (the response store has no event history table)
        foreach (var old in decision.Replaced)
            _logger.LogInformation(
                "Response event {Old} ({Capture} {Censor}, {OldT0} to {OldEnd}, method run {OldRun}, run {OldAnalysisRun}) of loop {Loop} replaced by recalculated event {New} (method run {NewRun}) of run {Run}",
                old.EventId, old.CaptureState, old.CensorReason, DateTimeOffset.FromUnixTimeMilliseconds(old.T0Ms),
                old.TEndMs is { } end ? DateTimeOffset.FromUnixTimeMilliseconds(end) : null, old.MethodRunId, old.AnalysisRunId,
                loopId, incoming.EventId, incoming.MethodRunId, incoming.RunId);
        return decision;
    }

    private static async Task<List<StoredResponseEvent>> FindAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string loopId,
        IncomingResponseEvent e, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(FindSql, conn, tx);
        cmd.Parameters.AddWithValue("eventId", e.EventId);
        cmd.Parameters.AddWithValue("loopId", loopId);
        cmd.Parameters.AddWithValue("t0", e.T0Ms);
        cmd.Parameters.AddWithValue("tEnd", e.TEndMs);
        cmd.Parameters.AddWithValue("maxSpan", BackfillResponseRule.MaxEventSpanMs);
        var list = new List<StoredResponseEvent>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new StoredResponseEvent(r.GetGuid(0), r.GetGuid(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3),
                r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetGuid(6), r.GetBoolean(7)));
        return list;
    }

    /// <summary>The per-run log line: on the run's first event and every 100th.</summary>
    private void Tally(Guid runId, BackfillResponseAction action)
    {
        if (!_tallies.ContainsKey(runId) && _tallies.Count >= CacheLimit) _tallies.Clear();
        var t = _tallies.GetOrAdd(runId, _ => new int[3]);
        t[(int)action]++;
        var total = t[0] + t[1] + t[2];
        if (total == 1 || total % SummaryEvery == 0)
            _logger.LogInformation("Recalculated response events of run {Run}: {Inserted} inserted, {Replaced} replaced, {Skipped} skipped",
                runId, t[0], t[1], t[2]);
    }

    private static string? Str(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
