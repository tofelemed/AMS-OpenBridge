// Loop types Phase 3, System Response (CHG-293 storage + read, CHG-294 republish): the cascade pair records of the Response
// job in analytics.cascade_response_pair. ResponseResultStore routes a CASCADE_PAIR_RESPONSE record here before its G12 checks.
// Idempotent on pair_record_id (a re-delivery updates the same row). When the structure's newest (state, value to 0.1,
// reason) moves, the master's and slave's envelopes are re-published so the Long job's cause rule gets the model-based ratio;
// a publish failure is logged and never fails the record (it is stored; the next publish of those loops carries it).
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Traverse.CplmApi.Services.Structures;

public sealed class CascadePairStore
{
    private readonly NpgsqlDataSource _db;
    private readonly ICpmLoopRegistryService? _registry;
    private readonly ILogger _logger;

    /// <param name="registry">The envelope publisher (a singleton, like this store). Null = store only, no republish (tests).</param>
    public CascadePairStore([FromKeyedServices("cplm")] NpgsqlDataSource db, ICpmLoopRegistryService? registry = null,
        ILogger<CascadePairStore>? logger = null)
    {
        _db = db;
        _registry = registry;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    internal const string UpsertSql = """
        INSERT INTO analytics.cascade_response_pair
            (pair_record_id, structure_id, master_loop_id, slave_loop_id, speed_ratio, speed_ratio_state, speed_ratio_reason,
             speed_ratio_basis, ratio_lower_bound, inner_event_id, outer_event_id, inner_model_state, outer_model_state,
             computed_at_ms, purpose, record)
        VALUES (@pair, @structure, @master, @slave, @ratio, @state, @reason, @basis, @lower, @innerEvent, @outerEvent,
                @innerState, @outerState, @computed, @purpose, @record)
        ON CONFLICT (pair_record_id) DO UPDATE SET
            structure_id = EXCLUDED.structure_id, master_loop_id = EXCLUDED.master_loop_id, slave_loop_id = EXCLUDED.slave_loop_id,
            speed_ratio = EXCLUDED.speed_ratio, speed_ratio_state = EXCLUDED.speed_ratio_state,
            speed_ratio_reason = EXCLUDED.speed_ratio_reason, speed_ratio_basis = EXCLUDED.speed_ratio_basis,
            ratio_lower_bound = EXCLUDED.ratio_lower_bound, inner_event_id = EXCLUDED.inner_event_id,
            outer_event_id = EXCLUDED.outer_event_id, inner_model_state = EXCLUDED.inner_model_state,
            outer_model_state = EXCLUDED.outer_model_state, computed_at_ms = EXCLUDED.computed_at_ms,
            purpose = EXCLUDED.purpose, record = EXCLUDED.record
        """;

    /// <summary>The newest record first: computed_at_ms, then pair_record_id so a tie always picks the same row.</summary>
    internal const string NewestOrder = "computed_at_ms DESC, pair_record_id DESC";

    internal const string NewestSummarySql = $"""
        SELECT speed_ratio_state, speed_ratio, speed_ratio_reason
        FROM analytics.cascade_response_pair WHERE structure_id = @structure ORDER BY {NewestOrder} LIMIT 1
        """;

    /// <summary>The envelope read (CHG-294): the newest record of every structure in the publish batch, one query.</summary>
    internal const string LatestForStructuresSql = $"""
        SELECT DISTINCT ON (structure_id) structure_id AS StructureId, speed_ratio AS Value, speed_ratio_state AS State,
               speed_ratio_basis AS Basis, speed_ratio_reason AS Reason, computed_at_ms AS AtMs,
               inner_event_id AS InnerEventId, outer_event_id AS OuterEventId,
               inner_model_state AS InnerModelState, outer_model_state AS OuterModelState
        FROM analytics.cascade_response_pair WHERE structure_id = ANY(@ids)
        ORDER BY structure_id, {NewestOrder}
        """;

    /// <summary>Stores one parsed record; true when stored. Then republishes the members when the structure's ratio moved.</summary>
    public async Task<bool> ApplyAsync(CascadePairRecord rec, CancellationToken ct)
    {
        await CascadePairSchema.EnsureAsync(_db, ct);
        CascadePairSummary? before, after;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            before = await NewestAsync(conn, tx, rec.StructureId, ct);
            await using (var cmd = new NpgsqlCommand(UpsertSql, conn, tx))
            {
                cmd.Parameters.AddWithValue("pair", rec.PairRecordId);
                cmd.Parameters.AddWithValue("structure", rec.StructureId);
                cmd.Parameters.AddWithValue("master", (object?)rec.MasterLoopId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("slave", (object?)rec.SlaveLoopId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("ratio", (object?)rec.SpeedRatio ?? DBNull.Value);
                cmd.Parameters.AddWithValue("state", rec.State);
                cmd.Parameters.AddWithValue("reason", (object?)rec.Reason ?? DBNull.Value);
                cmd.Parameters.AddWithValue("basis", rec.Basis);
                cmd.Parameters.AddWithValue("lower", (object?)rec.RatioLowerBound ?? DBNull.Value);
                cmd.Parameters.AddWithValue("innerEvent", (object?)rec.InnerEventId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("outerEvent", (object?)rec.OuterEventId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("innerState", (object?)rec.InnerModelState ?? DBNull.Value);
                cmd.Parameters.AddWithValue("outerState", (object?)rec.OuterModelState ?? DBNull.Value);
                cmd.Parameters.AddWithValue("computed", rec.ComputedAtMs);
                cmd.Parameters.AddWithValue("purpose", rec.Purpose);
                cmd.Parameters.Add(new NpgsqlParameter("record", NpgsqlDbType.Jsonb) { Value = rec.Json });
                await cmd.ExecuteNonQueryAsync(ct);
            }
            after = await NewestAsync(conn, tx, rec.StructureId, ct);
            await tx.CommitAsync(ct);
        }

        if (CascadePairRules.Changed(before, after)) await RepublishAsync(rec, ct);
        return true;
    }

    private static async Task<CascadePairSummary?> NewestAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid structure, CancellationToken ct)
    {
        // value tuples map by position; State is NOT NULL in the table, so a null State means "no record yet"
        var r = await conn.QueryFirstOrDefaultAsync<(string? State, double? Value, string? Reason)>(
            new CommandDefinition(NewestSummarySql, new { structure }, tx, cancellationToken: ct));
        return r.State is null ? null : new CascadePairSummary(r.State, r.Value, r.Reason);
    }

    /// <summary>The record is committed: a failure here is logged, never thrown (no retry of the record).</summary>
    private async Task RepublishAsync(CascadePairRecord rec, CancellationToken ct)
    {
        var members = rec.Members();
        if (_registry is null || members.Count == 0) return;
        try
        {
            await _registry.PublishEvidenceBatchAsync(members, ct);
            _logger.LogInformation("Cascade {Structure}: speed ratio now {State} {Value}; re-published {Members}",
                rec.StructureId, rec.State, rec.SpeedRatio, string.Join(", ", members));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cascade pair record {Pair} stored; re-publishing {Members} failed (the next publish of those loops carries it)",
                rec.PairRecordId, string.Join(", ", members));
        }
    }

    private sealed class LatestRow
    {
        public Guid StructureId { get; set; }
        public double? Value { get; set; }
        public string State { get; set; } = "";
        public string Basis { get; set; } = "";
        public string? Reason { get; set; }
        public long AtMs { get; set; }
        public Guid? InnerEventId { get; set; }
        public Guid? OuterEventId { get; set; }
        public string? InnerModelState { get; set; }
        public string? OuterModelState { get; set; }
    }

    /// <summary>
    /// CHG-294: the newest record of each structure, for one publish batch. A database that has no pair table yet (the store
    /// creates it at the first record) has no ratio to send: an empty answer, so every envelope stays as it was.
    /// </summary>
    public static async Task<Dictionary<Guid, EnvelopeSpeedRatio>> ReadLatestAsync(NpgsqlConnection conn, IReadOnlyCollection<Guid> structureIds)
    {
        if (structureIds.Count == 0) return new Dictionary<Guid, EnvelopeSpeedRatio>();
        try
        {
            var rows = await conn.QueryAsync<LatestRow>(LatestForStructuresSql, new { ids = structureIds.Distinct().ToArray() });
            return rows.ToDictionary(r => r.StructureId,
                r => new EnvelopeSpeedRatio(r.Value, r.State, r.Basis, r.Reason, r.AtMs, r.InnerEventId, r.OuterEventId,
                    r.InnerModelState, r.OuterModelState));                                       // R02 M1 (CHG-394)
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return new Dictionary<Guid, EnvelopeSpeedRatio>();
        }
    }

    // ── the structure's response endpoint (CHG-293) ─────────────────────────────

    /// <summary>Null when the structure id is unknown; otherwise its records verbatim, newest first, at most <paramref name="limit"/>.</summary>
    public async Task<IReadOnlyList<string>?> HistoryAsync(Guid structureId, int limit, CancellationToken ct)
    {
        await CascadePairSchema.EnsureAsync(_db, ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        var known = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM cpm.control_structure WHERE structure_id = @structureId)", new { structureId }, cancellationToken: ct));
        if (!known) return null;
        return (await conn.QueryAsync<string>(new CommandDefinition($"""
            SELECT record::text FROM analytics.cascade_response_pair WHERE structure_id = @structureId ORDER BY {NewestOrder} LIMIT @limit
            """, new { structureId, limit }, cancellationToken: ct))).ToList();
    }

    // ── retention (CHG-293) ─────────────────────────────────────────────────────

    /// <summary>
    /// Deletes records older than <paramref name="days"/> (the RESPONSE row of retention_policy), batched, except the newest
    /// record of each structure (the one the envelope carries). Nothing to do while the table does not exist. Returns rows deleted.
    /// </summary>
    public static async Task<int> PurgeAsync(NpgsqlDataSource db, int days, int batch, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            await using var conn = await db.OpenConnectionAsync(ct);
            if (await conn.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT to_regclass(@t)::text",
                    new { t = CascadePairSchema.Table }, cancellationToken: ct)) is null) return total;
            var n = await conn.ExecuteAsync(new CommandDefinition($"""
                DELETE FROM analytics.cascade_response_pair WHERE pair_record_id IN (
                    SELECT p.pair_record_id FROM analytics.cascade_response_pair p
                    WHERE p.created_at < NOW() - make_interval(days => @days)
                      AND p.pair_record_id NOT IN (SELECT DISTINCT ON (structure_id) pair_record_id
                                                   FROM analytics.cascade_response_pair ORDER BY structure_id, {NewestOrder})
                    ORDER BY p.created_at LIMIT @batch FOR UPDATE SKIP LOCKED)
                """, new { days, batch }, commandTimeout: 600, cancellationToken: ct));
            total += n;
            if (n < batch) return total;
        }
    }
}
