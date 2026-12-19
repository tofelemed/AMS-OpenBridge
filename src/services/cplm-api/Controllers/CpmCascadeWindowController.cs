// Loop types Phase 4 (CHG-349): one past window of a loop as a cascade pair, for Replay, the Window Inspector and Calculations.
// The partner's raw samples are not served here: the UI reads them through the historian with the partner's loop id.
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Traverse.CplmApi.Services.Structures;

namespace Traverse.CplmApi.Controllers;

[ApiController]
[Route("api/v1/cpm/loops")]
[Authorize(Policy = "analytics.view")]
public sealed class CpmCascadeWindowController : ControllerBase
{
    private readonly NpgsqlDataSource _db;

    public CpmCascadeWindowController([FromKeyedServices("cplm")] NpgsqlDataSource db) => _db = db;

    /// <summary>The stored row of a loop at one window end: LIVE first, else the newest of any purpose (payload.cascade verbatim).</summary>
    internal const string RowSql = """
        SELECT loop_id AS LoopId, window_start AS WindowStart, window_end AS WindowEnd, diagnosis AS Diagnosis,
               CASE WHEN jsonb_typeof(payload->'cascade') = 'object' THEN (payload->'cascade')::text END AS CascadeJson,
               payload->>'normal_mode' AS NormalMode,
               CASE WHEN jsonb_typeof(payload->'normal_mode_pct') = 'number' THEN (payload->>'normal_mode_pct')::float8 END AS NormalModePct
        FROM analytics.cplm_gate_results
        WHERE lower(loop_id) = lower(@loopId) AND window_kind = @windowKind AND window_end = @windowEnd
        ORDER BY (purpose = 'LIVE') DESC, created_at DESC
        LIMIT 1
        """;

    /// <summary>Every structure ever confirmed that the loop belongs to, one row per member (display names from the registry).</summary>
    internal const string StructuresSql = """
        SELECT s.structure_id AS StructureId, s.kind AS Kind, s.name AS Name, s.status AS Status, s.valid_from AS ValidFrom,
               s.valid_to AS ValidTo, s.confirmed_at AS ConfirmedAt, s.retired_at AS RetiredAt,
               m.loop_id AS LoopId, m.role AS Role, m.output_drives AS OutputDrives, r.display_name AS DisplayName
        FROM cpm.control_structure s
        JOIN cpm.control_structure_member m ON m.structure_id = s.structure_id
        LEFT JOIN cpm.loop_registry r ON r.loop_id = m.loop_id
        WHERE (s.status = 'CONFIRMED' OR (s.status = 'RETIRED' AND s.confirmed_at IS NOT NULL))
          AND s.structure_id IN (SELECT x.structure_id FROM cpm.control_structure_member x WHERE lower(x.loop_id) = lower(@loopId))
        ORDER BY s.structure_id, m.role, m.loop_id
        """;

    private sealed class StructureRow
    {
        public Guid StructureId { get; set; }
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTime ValidFrom { get; set; }
        public DateTime? ValidTo { get; set; }
        public DateTime? ConfirmedAt { get; set; }
        public DateTime? RetiredAt { get; set; }
        public string LoopId { get; set; } = "";
        public string Role { get; set; } = "";
        public string? OutputDrives { get; set; }
        public string? DisplayName { get; set; }
    }

    private sealed class Registered { public string LoopId { get; set; } = ""; }

    private sealed class Row
    {
        public string LoopId { get; set; } = "";
        public DateTime WindowStart { get; set; }
        public DateTime WindowEnd { get; set; }
        public string? Diagnosis { get; set; }
        public string? CascadeJson { get; set; }
        public string? NormalMode { get; set; }
        public double? NormalModePct { get; set; }

        public CascadeWindowRow View() => new(LoopId, Utc(WindowStart), Utc(WindowEnd), Diagnosis, CascadeJson, NormalMode, NormalModePct);
    }

    /// <summary>
    /// GET loops/{loopId}/windows/cascade?windowKind=12h&amp;windowEnd=ISO - 404 for an unregistered loop, 400 without windowEnd;
    /// 200 with nulls and a `reason` (NOT_A_CASCADE_MEMBER / NO_WINDOW / NO_PAIR_RESULT) for a standalone loop or a missing
    /// window. Body: {loopId, windowKind, windowStart, windowEnd, reason, role, structure, partner, cascade, stateSegments,
    /// stateSegmentsTruncated, normalMode, normalModePct}.
    /// </summary>
    [HttpGet("{loopId}/windows/cascade")]
    public async Task<IActionResult> GetCascadeWindow(string loopId, [FromQuery] string? windowKind = null,
        [FromQuery] DateTimeOffset? windowEnd = null, CancellationToken ct = default)
    {
        if (windowEnd is null) return BadRequest(new { error = "windowEnd is required (ISO 8601, the window's end)" });
        var kind = string.IsNullOrWhiteSpace(windowKind) ? "12h" : windowKind.Trim().ToLowerInvariant();
        var end = windowEnd.Value.UtcDateTime;
        await using var conn = await _db.OpenConnectionAsync(ct);
        var registered = await conn.QueryFirstOrDefaultAsync<Registered>(new CommandDefinition(
            "SELECT loop_id AS LoopId FROM cpm.loop_registry WHERE lower(loop_id) = lower(@loopId) LIMIT 1", new { loopId }, cancellationToken: ct));
        if (registered is null) return NotFound(new { error = "LOOP_NOT_FOUND", loopId });

        async Task<CascadeWindowRow?> RowAsync(string id) => (await conn.QueryFirstOrDefaultAsync<Row>(new CommandDefinition(RowSql,
            new { loopId = id, windowKind = kind, windowEnd = end }, cancellationToken: ct)))?.View();

        var own = await RowAsync(registered.LoopId);
        List<StructureRow> rows;
        try
        {
            rows = (await conn.QueryAsync<StructureRow>(new CommandDefinition(StructuresSql, new { loopId = registered.LoopId }, cancellationToken: ct))).ToList();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable) { rows = new List<StructureRow>(); }
        var structures = rows.GroupBy(r => r.StructureId).Select(g =>
        {
            var s = g.First();
            return new CascadeWindowStructure(new TimelineStructure(s.StructureId, s.Kind, s.Status, Utc(s.ValidFrom), Utc(s.ValidTo),
                    Utc(s.ConfirmedAt), Utc(s.RetiredAt)), s.Name,
                g.Select(m => new CascadeWindowMember(m.LoopId, m.Role, m.OutputDrives, m.DisplayName)).ToList());
        }).ToList();

        // the partner's row and name: read once the view knows who the partner is (from the cascade object or the structure)
        var partnerRows = new Dictionary<string, CascadeWindowRow?>(StringComparer.OrdinalIgnoreCase);
        var names = rows.GroupBy(r => r.LoopId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().DisplayName, StringComparer.OrdinalIgnoreCase);
        var partnerId = CascadeWindowView.Build(registered.LoopId, kind, end, own, structures, _ => null, _ => null)["partner"] is Dictionary<string, object?> p
            ? (string?)p["loopId"] : null;
        if (partnerId is not null)
        {
            partnerRows[partnerId] = await RowAsync(partnerId);
            if (!names.ContainsKey(partnerId))
                names[partnerId] = await conn.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
                    "SELECT display_name FROM cpm.loop_registry WHERE lower(loop_id) = lower(@id) LIMIT 1", new { id = partnerId }, cancellationToken: ct));
        }
        return Ok(CascadeWindowView.Build(registered.LoopId, kind, end, own, structures,
            id => partnerRows.GetValueOrDefault(id), id => names.GetValueOrDefault(id)));
    }

    private static DateTime Utc(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? t) => t is { } v ? Utc(v) : null;
}
