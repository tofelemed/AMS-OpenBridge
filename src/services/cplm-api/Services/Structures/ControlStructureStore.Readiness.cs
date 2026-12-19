// CHG-357 (loop types Phase 5: ratio, split range, override, feedforward): the database side of readiness and of the Phase 5
// conflict rules. One set-based query each: the active registry signal roles of the member loops (cpm.loop_tag_map), and the
// active confirmed memberships of the member loops. A cascade needs neither read for readiness (it is always ready).
// CHG-358: the readiness reads behind GET /structures/{id}/readiness and POST /structures/readiness.
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Structures;

public sealed partial class ControlStructureStore
{
    /// <summary>A stored structure's readiness; null when the structure does not exist.</summary>
    public async Task<(StructureView Structure, ReadinessResult Readiness)?> ReadinessAsync(Guid id, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        var s = await LoadAsync(conn, null, id, forUpdate: false);
        if (s is null) return null;
        var readiness = await ReadinessOfAsync(conn, null, s.Kind, s.Members.Select(m => (m.LoopId, m.Role)).ToList(), ParametersText(s.Parameters));
        return (s, readiness);
    }

    /// <summary>A draft's readiness: the request is checked as a save would check it (StructureValidationException), the
    /// members are matched to the registry, nothing is written.</summary>
    public async Task<(string Kind, ReadinessResult Readiness)> DraftReadinessAsync(StructureRequest? req, CancellationToken ct)
    {
        var v = ControlStructureRules.Validate(req, DateTime.UtcNow);
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        var members = await ResolveMembersAsync(conn, null, v.Members);
        return (v.Kind, await ReadinessOfAsync(conn, null, v.Kind, members.Select(m => (m.LoopId, m.Role)).ToList(), v.ParametersJson));
    }

    private static async Task<ReadinessResult> ReadinessOfAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string kind,
        IReadOnlyList<(string LoopId, string Role)> members, string? parametersJson)
    {
        var declared = kind == StructureKinds.Cascade
            ? new Dictionary<string, IReadOnlySet<string>>()
            : await DeclaredRolesAsync(conn, tx, members.Select(m => m.LoopId).ToList());
        return StructureReadiness.Evaluate(kind, members, parametersJson, declared);
    }

    /// <summary>The active registry signal roles (upper case) of the given loops, one query.</summary>
    private static async Task<Dictionary<string, IReadOnlySet<string>>> DeclaredRolesAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        IReadOnlyList<string> loopIds)
    {
        var result = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        if (loopIds.Count == 0) return result;
        var rows = await conn.QueryAsync<(string LoopId, string Role)>("""
            SELECT loop_id, upper(signal_role) FROM cpm.loop_tag_map WHERE is_active AND lower(loop_id) = ANY(@lower)
            """, new { lower = loopIds.Select(l => l.ToLowerInvariant()).Distinct().ToArray() }, tx);
        foreach (var g in rows.GroupBy(r => r.LoopId, StringComparer.OrdinalIgnoreCase))
            result[g.Key] = g.Select(r => r.Role).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>The members (in the roles the conflict rules use) of the confirmed structures in force at any time from
    /// <paramref name="from"/> on, for the given loops, other than <paramref name="except"/>.</summary>
    private static async Task<IReadOnlyList<StructureConflicts.ActiveMember>> ActiveMembersAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        DateTime from, Guid? except, IReadOnlyList<StructureMember> members)
    {
        var rows = await conn.QueryAsync<(Guid Id, string Name, string Kind, string LoopId, string Role)>("""
            SELECT s.structure_id, s.name, s.kind, m.loop_id, m.role
            FROM cpm.control_structure s
            JOIN cpm.control_structure_member m ON m.structure_id = s.structure_id
            WHERE s.status = 'CONFIRMED' AND (s.valid_to IS NULL OR s.valid_to > @from)
              AND (@except::uuid IS NULL OR s.structure_id <> @except)
              AND m.role = ANY(@roles) AND lower(m.loop_id) = ANY(@lower)
            """, new
        {
            from, except, roles = StructureConflicts.Roles,
            lower = members.Select(m => m.LoopId.ToLowerInvariant()).Distinct().ToArray(),
        }, tx);
        return rows.Select(r => new StructureConflicts.ActiveMember(r.Id, r.Name, r.Kind, r.LoopId, r.Role)).ToList();
    }

    /// <summary>Every rule for a structure about to be active: the cascade graph (a cascade) and the Phase 5 rules (all kinds).</summary>
    private static async Task EnsureActivationFitsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string kind, IReadOnlyList<StructureMember> members,
        DateTime from, Guid? except)
    {
        if (kind == StructureKinds.Cascade)
            ControlStructureRules.EnsureCascadeFits(members, await ActiveCascadesAsync(conn, tx, from, except));
        StructureConflicts.EnsureFits(kind, members, await ActiveMembersAsync(conn, tx, from, except, members));
    }

    private static string ParametersText(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Undefined ? "{}" : parameters.GetRawText();
}
