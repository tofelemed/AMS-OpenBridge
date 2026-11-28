using System.Collections.Concurrent;
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-235 (data-gap backfill, Task 4.3 Part B) - stores one condition (G10 limit dwell, G11 freeze) the bounded
/// recalculation's detector replay found over a gap (purpose BACKFILL), by <see cref="BackfillConditionRule"/>, in ONE
/// transaction: lock the stored conditions of the loop, gate and kind that share its id or overlap its span, then insert
/// it, or delete the conditions it replaces (closed by the gap, or live's restart after the gap) and insert it, or skip.
///
/// The row has the live shape (analytics.condition_event, keyed on loop, gate, kind, start_ms): the screens list it like any
/// condition. The table has no run column, so <c>analysis_run_id</c>, <c>recalculated_at</c> and <c>replaced_conditions</c>
/// go into its evidence (no schema change); the live upsert's guard reads the run id there. A replaced condition is recorded
/// on the new one and in the log (one Information line each); the table keeps no history.
///
/// Single writer: called by the condition consumer (single-member group, one record at a time). Errors are passed on, exactly
/// like a live record's; CHG-238: the consumer retries a transient one (seek back) and skips a permanent one, which is also
/// logged here with the condition's identity. A retry is safe: one transaction, and the run's own row is skipped.
/// </summary>
public sealed class BackfillConditionWriter
{
    private const int CacheLimit = 256;
    private const int SummaryEvery = 100;
    private readonly ILogger _logger;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ConcurrentDictionary<Guid, int[]> _tallies = new();
    private long _blockedByOpen;
    private long _liveSuperseded;

    public BackfillConditionWriter(ILogger logger, Func<DateTimeOffset>? utcNow = null)
    {
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>The stored conditions of the loop, gate and kind with the new one's start or overlapping its span (bounded below
    /// by <see cref="BackfillConditionRule.MaxLookbackMs"/>; the loop index serves it), locked.</summary>
    internal const string FindSql = """
        SELECT loop_id AS LoopId, start_ms AS StartMs, last_ms AS LastMs, end_ms AS EndMs, state AS State,
               close_reason AS CloseReason, (evidence->>'analysis_run_id') AS RunId
        FROM analytics.condition_event
        WHERE lower(loop_id) = lower(@LoopId) AND gate = @Gate AND kind = @Kind
          AND start_ms <= @EndMs AND start_ms >= @StartMs - @Lookback
          AND (start_ms = @StartMs OR COALESCE(end_ms, last_ms) > @StartMs)
        ORDER BY start_ms
        FOR UPDATE
        """;

    internal const string DeleteSql = """
        DELETE FROM analytics.condition_event WHERE loop_id = @LoopId AND gate = @Gate AND kind = @Kind AND start_ms = @StartMs
        """;

    /// <summary>
    /// What was done with the record (Insert, Replace, Clean or Skip). A record without analysis_run_id, and a run's OPEN /
    /// UPDATE record, are skipped before any connection is opened.
    /// </summary>
    public async Task<BackfillConditionAction> PersistAsync(NpgsqlDataSource db, string json, ConditionRow row, CancellationToken ct)
    {
        if (BackfillConditionRule.RunIdOf(json) is not { } runId)
        {
            _logger.LogWarning("Recalculated condition without analysis_run_id skipped: loop {Loop}, {Gate} {Kind} starting {Start}",
                row.LoopId, row.Gate, row.Kind, DateTimeOffset.FromUnixTimeMilliseconds(row.StartMs));
            Tally(Guid.Empty, BackfillConditionAction.Skip);
            return BackfillConditionAction.Skip;
        }
        var incoming = BackfillConditionRule.Incoming(row, runId);
        if (!string.Equals(incoming.State, BackfillConditionRule.Closed, StringComparison.Ordinal))
        {
            // the decision needs no stored row for this: the CLOSED record that follows carries the whole condition. A progress
            // record is not a condition, so it stays out of the run's tally
            Report(BackfillConditionRule.Decide(incoming, Array.Empty<StoredCondition>()), incoming);
            return BackfillConditionAction.Skip;
        }
        try
        {
            await using var conn = await db.OpenConnectionAsync(ct);
            var decision = await PersistOnceAsync(conn, row, incoming, ct);
            Tally(runId, decision.Action);
            return decision.Action;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !DbErrorClassifier.IsTransient(ex))   // CHG-238: transient = retried
        {
            _logger.LogError(ex, "Recalculated condition NOT stored: loop {Loop}, {Gate} {Kind} starting {Start}, run {Run}",
                row.LoopId, row.Gate, row.Kind, DateTimeOffset.FromUnixTimeMilliseconds(row.StartMs), runId);
            throw;
        }
    }

    private async Task<BackfillConditionDecision> PersistOnceAsync(NpgsqlConnection conn, ConditionRow row, IncomingCondition incoming,
        CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        var stored = (await conn.QueryAsync<StoredRow>(new CommandDefinition(FindSql, new
        {
            row.LoopId, row.Gate, row.Kind, row.StartMs, incoming.EndMs, Lookback = BackfillConditionRule.MaxLookbackMs,
        }, tx, cancellationToken: ct))).Select(r => r.ToStored()).ToList();
        var decision = BackfillConditionRule.Decide(incoming, stored);
        if (decision.Action == BackfillConditionAction.Skip)
        {
            await tx.RollbackAsync(ct);
            Report(decision, incoming);
            return decision;
        }
        foreach (var old in decision.Replaced)
            await conn.ExecuteAsync(new CommandDefinition(DeleteSql, new { old.LoopId, row.Gate, row.Kind, old.StartMs }, tx, cancellationToken: ct));
        if (decision.Action != BackfillConditionAction.Clean)
        {
            var evidence = BackfillConditionRule.StampEvidence(row.Evidence, incoming.RunId, _utcNow(), decision.Replaced);
            await conn.ExecuteAsync(new CommandDefinition(ConditionEventStore.UpsertSql, row with { Evidence = evidence }, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
        // the record of each replaced condition (the table keeps no history)
        foreach (var old in decision.Replaced)
            _logger.LogInformation(
                "Condition {Gate} {Kind} of loop {Loop} ({OldStart} to {OldEnd}, {OldState} {OldReason}, run {OldRun}) replaced by the recalculated condition starting {Start} of run {Run}",
                row.Gate, row.Kind, old.LoopId, DateTimeOffset.FromUnixTimeMilliseconds(old.StartMs),
                DateTimeOffset.FromUnixTimeMilliseconds(old.SpanEndMs), old.State, old.CloseReason, old.AnalysisRunId,
                DateTimeOffset.FromUnixTimeMilliseconds(incoming.StartMs), incoming.RunId);
        return decision;
    }

    /// <summary>Recalculated conditions not stored because a live condition of the same loop, gate and kind was still open
    /// over their span (the consumer lagged on the live topic), since start. Fix round 1 (ruling).</summary>
    public long BlockedByOpenCount => Interlocked.Read(ref _blockedByOpen);

    /// <summary>Live condition writes skipped because a recalculated condition covers their span, since start.</summary>
    public long LiveSupersededCount => Interlocked.Read(ref _liveSuperseded);

    /// <summary>
    /// How a Skip is logged (fix round 1). Kept out by a still-open live row: Warning with both spans, counted - the gap stays
    /// unfilled for that condition. By a complete row with another start (a contradiction worth seeing): Information. Every
    /// other skip (the same condition already recorded, this run's own row, a progress record): Debug.
    /// </summary>
    internal void Report(BackfillConditionDecision d, IncomingCondition e)
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(e.StartMs);
        var end = DateTimeOffset.FromUnixTimeMilliseconds(e.EndMs);
        if (d.BlockedBy is { } b && !string.Equals(b.State, BackfillConditionRule.Closed, StringComparison.Ordinal))
        {
            var n = Interlocked.Increment(ref _blockedByOpen);
            _logger.LogWarning(
                "Recalculated condition {Gate} {Kind} of loop {Loop} ({Start} to {End}, run {Run}) NOT stored: the live condition from {OpenStart} (last sample {OpenLast}) is still open ({Count} blocked since start)",
                e.Gate, e.Kind, e.LoopId, start, end, e.RunId, DateTimeOffset.FromUnixTimeMilliseconds(b.StartMs),
                DateTimeOffset.FromUnixTimeMilliseconds(b.LastMs), n);
        }
        else if (d.BlockedBy is { } c && c.StartMs != e.StartMs)
            _logger.LogInformation(
                "Recalculated condition {Gate} {Kind} of loop {Loop} ({Start} to {End}, run {Run}) NOT stored: it overlaps the {State} condition from {OtherStart} to {OtherEnd}",
                e.Gate, e.Kind, e.LoopId, start, end, e.RunId, c.State, DateTimeOffset.FromUnixTimeMilliseconds(c.StartMs),
                DateTimeOffset.FromUnixTimeMilliseconds(c.SpanEndMs));
        else
            _logger.LogDebug("Recalculated condition kept out: loop {Loop}, {Gate} {Kind} starting {Start}, run {Run}: {Reason}",
                e.LoopId, e.Gate, e.Kind, start, e.RunId, d.Reason);
    }

    /// <summary>A live condition the live upsert did not write because a recalculated condition covers its span (fix round 1):
    /// counted; Information on the first and every 100th, Debug otherwise.</summary>
    public void NoteLiveSuperseded(ConditionRow row)
    {
        var n = Interlocked.Increment(ref _liveSuperseded);
        if (n == 1 || n % SummaryEvery == 0)
            _logger.LogInformation("live condition superseded by recalculation: {Gate} {Kind} of loop {Loop} starting {Start} ({State}) not written ({Count} since start)",
                row.Gate, row.Kind, row.LoopId, DateTimeOffset.FromUnixTimeMilliseconds(row.StartMs), row.State, n);
        else
            _logger.LogDebug("live condition superseded by recalculation: {Gate} {Kind} of loop {Loop} starting {Start} ({State})",
                row.Gate, row.Kind, row.LoopId, DateTimeOffset.FromUnixTimeMilliseconds(row.StartMs), row.State);
    }

    /// <summary>The per-run log line: on the run's first record and every 100th.</summary>
    private void Tally(Guid runId, BackfillConditionAction action)
    {
        if (!_tallies.ContainsKey(runId) && _tallies.Count >= CacheLimit) _tallies.Clear();
        var t = _tallies.GetOrAdd(runId, _ => new int[4]);
        t[(int)action]++;
        var total = t.Sum();
        if (total == 1 || total % SummaryEvery == 0)
            _logger.LogInformation("Recalculated conditions of run {Run}: {Inserted} inserted, {Replaced} replaced, {Cleaned} cleaned, {Skipped} skipped",
                runId, t[0], t[1], t[2], t[3]);
    }

    /// <summary>Dapper's shape of a stored row (the run id read from evidence as text).</summary>
    private sealed class StoredRow
    {
        public string LoopId { get; set; } = "";
        public long StartMs { get; set; }
        public long LastMs { get; set; }
        public long? EndMs { get; set; }
        public string State { get; set; } = "";
        public string CloseReason { get; set; } = "";
        public string? RunId { get; set; }

        public StoredCondition ToStored() =>
            new(LoopId, StartMs, LastMs, EndMs, State, CloseReason, BackfillResponseRule.RunIdOf(RunId));
    }
}
