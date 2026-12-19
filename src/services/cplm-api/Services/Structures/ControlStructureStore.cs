// Loop types Phase 1 (design sections 1-3): control structures in traverse_cplm - the reads, and the shared steps of the
// writes (ControlStructureStore.Writes.cs). Every change that touches an active structure re-publishes the metadata
// envelope of every member, including a loop that leaves.
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Structures;

public sealed partial class ControlStructureStore
{
    public const int MaxListRows = 500;
    /// <summary>Serialises every structure write: the one-master and no-circle checks read the other structures.</summary>
    private const long WriteLockKey = 7_426_026_001;

    private static readonly JsonSerializerOptions SnapshotJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly NpgsqlDataSource _db;
    private readonly ICpmLoopRegistryService _registry;
    private readonly ILogger<ControlStructureStore> _logger;
    private static int _schemaEnsured;

    public ControlStructureStore([FromKeyedServices("cplm")] NpgsqlDataSource db, ICpmLoopRegistryService registry, ILogger<ControlStructureStore> logger)
    {
        _db = db; _registry = registry; _logger = logger;
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _schemaEnsured, 1, 0) != 0) return;
        try
        {
            await using var conn = await _db.OpenConnectionAsync(ct);
            await conn.ExecuteAsync(ControlStructureSchema.Ddl);
        }
        catch
        {
            Interlocked.Exchange(ref _schemaEnsured, 0);
            throw;
        }
    }

    // ── reads ────────────────────────────────────────────────────────────────

    private sealed class StructureRow
    {
        public Guid structure_id { get; set; }
        public string kind { get; set; } = "";
        public string name { get; set; } = "";
        public string status { get; set; } = "";
        public DateTime valid_from { get; set; }
        public DateTime? valid_to { get; set; }
        public string parameters { get; set; } = "{}";
        public string? note { get; set; }
        public string created_by { get; set; } = "";
        public DateTime created_at { get; set; }
        public string? updated_by { get; set; }
        public DateTime updated_at { get; set; }
        public string? confirmed_by { get; set; }
        public DateTime? confirmed_at { get; set; }
        public string? retired_by { get; set; }
        public DateTime? retired_at { get; set; }
    }

    private sealed class MemberRow
    {
        public Guid structure_id { get; set; }
        public string loop_id { get; set; } = "";
        public string role { get; set; } = "";
        public string? output_drives { get; set; }
        public string parameters { get; set; } = "{}";
    }

    private const string StructureSelect = """
        SELECT structure_id, kind, name, status, valid_from, valid_to, parameters::text AS parameters, note, created_by, created_at,
               updated_by, updated_at, confirmed_by, confirmed_at, retired_by, retired_at
        FROM cpm.control_structure s
        """;

    /// <summary>Structures, newest first, filtered by member loop (any casing), status and kind.</summary>
    public async Task<IReadOnlyList<StructureView>> ListAsync(string? loopId, string? status, string? kind, CancellationToken ct)
    {
        status = Code(status, StructureStatuses.All, "status");
        kind = Code(kind, StructureKinds.All, "type");
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = (await conn.QueryAsync<StructureRow>(StructureSelect + """
             WHERE (@status::text IS NULL OR s.status = @status) AND (@kind::text IS NULL OR s.kind = @kind)
               AND (@loopId::text IS NULL OR EXISTS (SELECT 1 FROM cpm.control_structure_member m
                                                    WHERE m.structure_id = s.structure_id AND lower(m.loop_id) = lower(@loopId)))
             ORDER BY s.created_at DESC
             LIMIT @limit
            """, new { status, kind, loopId = string.IsNullOrWhiteSpace(loopId) ? null : loopId.Trim(), limit = MaxListRows })).ToList();
        return await WithMembersAsync(conn, null, rows);
    }

    public async Task<StructureView?> GetAsync(Guid id, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await LoadAsync(conn, null, id, forUpdate: false);
    }

    /// <summary>Every change of one structure, oldest first; null when the structure does not exist.</summary>
    public async Task<IReadOnlyList<StructureHistoryView>?> HistoryAsync(Guid id, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        if (await conn.ExecuteScalarAsync<int>("SELECT count(*)::int FROM cpm.control_structure WHERE structure_id = @id", new { id }) == 0) return null;
        var rows = await conn.QueryAsync<(long HistoryId, Guid StructureId, string Action, string? Before, string? After, string Actor, DateTime At, string? Note)>("""
            SELECT history_id, structure_id, action, before_state::text, after_state::text, actor, at, note
            FROM cpm.control_structure_history WHERE structure_id = @id ORDER BY at, history_id
            """, new { id });
        return rows.Select(r => new StructureHistoryView(r.HistoryId, r.StructureId, r.Action,
            r.Before is null ? null : Json(r.Before), r.After is null ? null : Json(r.After), r.Actor, Utc(r.At), r.Note)).ToList();
    }

    private static async Task<StructureView?> LoadAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid id, bool forUpdate)
    {
        var row = await conn.QueryFirstOrDefaultAsync<StructureRow>(
            StructureSelect + " WHERE s.structure_id = @id" + (forUpdate ? " FOR UPDATE" : ""), new { id }, tx);
        return row is null ? null : (await WithMembersAsync(conn, tx, new[] { row }))[0];
    }

    private static async Task<IReadOnlyList<StructureView>> WithMembersAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, IReadOnlyList<StructureRow> rows)
    {
        if (rows.Count == 0) return Array.Empty<StructureView>();
        var members = (await conn.QueryAsync<MemberRow>("""
                SELECT structure_id, loop_id, role, output_drives, parameters::text AS parameters
                FROM cpm.control_structure_member WHERE structure_id = ANY(@ids) ORDER BY role, loop_id
                """, new { ids = rows.Select(r => r.structure_id).ToArray() }, tx))
            .GroupBy(m => m.structure_id)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<StructureMemberView>)g
                .Select(m => new StructureMemberView(m.loop_id, m.role, m.output_drives, Json(m.parameters))).ToList());
        return rows.Select(r => new StructureView(r.structure_id, r.kind, r.name, r.status, Utc(r.valid_from), r.valid_to is { } vt ? Utc(vt) : null,
            Json(r.parameters), r.note, r.created_by, Utc(r.created_at), r.updated_by, Utc(r.updated_at), r.confirmed_by,
            r.confirmed_at is { } ca ? Utc(ca) : null, r.retired_by, r.retired_at is { } ra ? Utc(ra) : null,
            members.GetValueOrDefault(r.structure_id) ?? Array.Empty<StructureMemberView>())).ToList();
    }

    // ── shared steps of the writes ───────────────────────────────────────────

    /// <summary>Matches each member to its registered loop (stored casing) and refuses an unknown or retired loop.</summary>
    private static async Task<IReadOnlyList<StructureMember>> ResolveMembersAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, IReadOnlyList<StructureMember> members)
    {
        var lower = members.Select(m => m.LoopId.ToLowerInvariant()).Distinct().ToArray();
        var stored = (await conn.QueryAsync<(string LoopId, bool IsActive)>(
                "SELECT loop_id, is_active FROM cpm.loop_registry WHERE lower(loop_id) = ANY(@lower)", new { lower }, tx))
            .ToDictionary(r => r.LoopId.ToLowerInvariant(), r => r);
        var problems = new List<string>();
        var resolved = new List<StructureMember>(members.Count);
        foreach (var m in members)
        {
            if (!stored.TryGetValue(m.LoopId.ToLowerInvariant(), out var loop)) { problems.Add($"{m.LoopId} is not a registered loop."); continue; }
            if (!loop.IsActive) { problems.Add($"{loop.LoopId} is retired. Restore it first."); continue; }
            resolved.Add(m with { LoopId = loop.LoopId });
        }
        if (problems.Count > 0) throw new StructureValidationException(string.Join(" ", problems));
        return resolved;
    }

    /// <summary>The confirmed cascades in force at any time from <paramref name="from"/> on (other than <paramref name="except"/>).</summary>
    private static async Task<IReadOnlyList<ControlStructureRules.CascadeEdge>> ActiveCascadesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, DateTime from, Guid? except)
    {
        var rows = await conn.QueryAsync<(Guid Id, string Name, string Master, string Slave)>("""
            SELECT s.structure_id, s.name, ma.loop_id, sl.loop_id
            FROM cpm.control_structure s
            JOIN cpm.control_structure_member ma ON ma.structure_id = s.structure_id AND ma.role = 'MASTER'
            JOIN cpm.control_structure_member sl ON sl.structure_id = s.structure_id AND sl.role = 'SLAVE'
            WHERE s.kind = 'CASCADE' AND s.status = 'CONFIRMED' AND (s.valid_to IS NULL OR s.valid_to > @from)
              AND (@except::uuid IS NULL OR s.structure_id <> @except)
            """, new { from, except }, tx);
        return rows.Select(r => new ControlStructureRules.CascadeEdge(r.Id, r.Name, r.Master, r.Slave)).ToList();
    }

    private static async Task LockAsync(NpgsqlConnection conn, NpgsqlTransaction tx) =>
        await conn.ExecuteAsync("SELECT pg_advisory_xact_lock(@key)", new { key = WriteLockKey }, tx);

    private static async Task RecordAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, string action, StructureView? before, StructureView? after, string actor, string? note) =>
        await conn.ExecuteAsync("""
            INSERT INTO cpm.control_structure_history (structure_id, action, before_state, after_state, actor, note)
            VALUES (@id, @action, @before::jsonb, @after::jsonb, @actor, @note)
            """, new { id, action, before = Snapshot(before), after = Snapshot(after), actor, note }, tx);

    private static string? Snapshot(StructureView? v) => v is null ? null : JsonSerializer.Serialize(v, SnapshotJson);

    /// <summary>Re-publishes the members' metadata envelopes. The change is committed: a failure is logged, never thrown
    /// (the next republish of those loops carries it).</summary>
    private async Task PublishAsync(IEnumerable<string> loopIds, CancellationToken ct)
    {
        var ids = loopIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return;
        try { await _registry.PublishEvidenceBatchAsync(ids, ct); }
        catch (Exception ex) { _logger.LogWarning(ex, "Structure change saved; re-publishing {Count} loop(s) failed (republish evidence retries it)", ids.Count); }
    }

    private static string? Code(string? value, string[] allowed, string what)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim().ToUpperInvariant();
        return allowed.Contains(v) ? v : throw new StructureValidationException($"Unknown {what} '{value.Trim()}'. Use one of: {string.Join(", ", allowed)}.");
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text).RootElement.Clone();

    private static DateTime Utc(DateTime t) => t.Kind == DateTimeKind.Utc ? t : t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc);
}
