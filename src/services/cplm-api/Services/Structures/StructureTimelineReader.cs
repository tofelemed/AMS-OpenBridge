// Loop types Phase 4 (CHG-345): the database half of StructureTimeline - the structures ever confirmed that a run's loops (and
// then their partners) belong to, the structures' cascade pair records and the registry rows the segments and context loops
// need. One query when no run loop was ever in a confirmed structure (every run of standalone loops), at most five otherwise.
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Structures;

/// <summary>What a bounded job gets about structures: the segments and the partners it must read as context. Empty = nothing
/// to send (the job's arguments / request stay exactly as before).</summary>
public sealed record StructureTimelineInputs(IReadOnlyList<StructureSegment> Segments, IReadOnlyList<ContextLoop> ContextLoops)
{
    public static readonly StructureTimelineInputs None = new(Array.Empty<StructureSegment>(), Array.Empty<ContextLoop>());
    public bool IsEmpty => Segments.Count == 0;
}

public static class StructureTimelineReader
{
    /// <summary>Every member of each structure ever confirmed that one of @ids (lower case) belongs to.</summary>
    internal const string StructuresSql = """
        SELECT s.structure_id AS StructureId, s.kind AS Kind, s.status AS Status, s.valid_from AS ValidFrom, s.valid_to AS ValidTo,
               s.confirmed_at AS ConfirmedAt, s.retired_at AS RetiredAt, m.loop_id AS LoopId, m.role AS Role, m.output_drives AS OutputDrives,
               s.parameters::text AS Parameters
        FROM cpm.control_structure s
        JOIN cpm.control_structure_member m ON m.structure_id = s.structure_id
        WHERE (s.status = 'CONFIRMED' OR (s.status = 'RETIRED' AND s.confirmed_at IS NOT NULL))
          AND s.structure_id IN (SELECT x.structure_id FROM cpm.control_structure_member x WHERE lower(x.loop_id) = ANY(@ids))
        """;

    /// <summary>The cascade pair records before the range end, in the store's order (CascadePairStore.NewestOrder reversed).</summary>
    internal const string PairRecordsSql = """
        SELECT structure_id AS StructureId, pair_record_id AS PairRecordId, speed_ratio AS Value, speed_ratio_state AS State,
               speed_ratio_basis AS Basis, speed_ratio_reason AS Reason, computed_at_ms AS AtMs,
               inner_event_id AS InnerEventId, outer_event_id AS OuterEventId,
               inner_model_state AS InnerModelState, outer_model_state AS OuterModelState
        FROM analytics.cascade_response_pair
        WHERE structure_id = ANY(@ids) AND computed_at_ms < @toMs
        ORDER BY structure_id, computed_at_ms, pair_record_id
        """;

    /// <summary>The registry facts of the listed loops: normal mode, loop class (CHG-415), required duty (CHG-399), and for a
    /// context loop what --loops-b64 carries (site and loop type as BackfillRecalcSql reads them) plus the declared acquisition
    /// grid.</summary>
    internal const string RegistrySql = """
        SELECT loop_id AS LoopId, normal_mode AS NormalMode, loop_class::text AS LoopClass, required_duty::text AS RequiredDuty,
               COALESCE(site, '') AS Site, COALESCE(loop_type, '') AS LoopType,
               asset_id AS AssetId,
               CASE WHEN jsonb_typeof(acquisition->'grid_seconds') = 'number' THEN (acquisition->>'grid_seconds')::float8 END AS GridSeconds
        FROM cpm.loop_registry WHERE lower(loop_id) = ANY(@ids)
        """;

    private sealed class Row
    {
        public Guid StructureId { get; set; }
        public string Kind { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTime ValidFrom { get; set; }
        public DateTime? ValidTo { get; set; }
        public DateTime? ConfirmedAt { get; set; }
        public DateTime? RetiredAt { get; set; }
        public string LoopId { get; set; } = "";
        public string Role { get; set; } = "";
        public string? OutputDrives { get; set; }
        public string? Parameters { get; set; }
    }

    private sealed class PairRow
    {
        public Guid StructureId { get; set; }
        public Guid PairRecordId { get; set; }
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

    private sealed class RegistryRow
    {
        public string LoopId { get; set; } = "";
        public string? NormalMode { get; set; }
        public string? LoopClass { get; set; }
        public string? RequiredDuty { get; set; }
        public string Site { get; set; } = "";
        public string LoopType { get; set; } = "";
        public Guid? AssetId { get; set; }
        public double? GridSeconds { get; set; }
    }

    /// <summary>
    /// The segments of <paramref name="runLoops"/> and their partners over [<paramref name="fromMs"/>, <paramref name="toMs"/>),
    /// and the partners that are not run loops as context loops (device = <paramref name="device"/>, the run's own historian
    /// rule). A database without the structure tables has no structure: <see cref="StructureTimelineInputs.None"/>.
    /// </summary>
    public static async Task<StructureTimelineInputs> ReadAsync(NpgsqlConnection conn, IReadOnlyCollection<string> runLoops,
        long fromMs, long toMs, Func<string, string> device, CancellationToken ct)
    {
        if (runLoops.Count == 0 || toMs <= fromMs) return StructureTimelineInputs.None;
        try
        {
            var first = await StructuresAsync(conn, runLoops, ct);
            var (s1, m1) = Split(first);
            var listed = StructureTimeline.ListedLoops(runLoops, fromMs, toMs, s1, m1);
            if (listed.Count == 0) return StructureTimelineInputs.None;
            // the partners' own other memberships belong in their structure too
            var all = await StructuresAsync(conn, listed, ct);
            var (structures, members) = Split(all);
            var cascades = structures.Where(s => s.Kind == StructureEnvelope.CascadeKind).Select(s => s.StructureId).ToArray();
            var pairs = cascades.Length == 0 ? new List<TimelinePairRecord>() : await PairRecordsAsync(conn, cascades, toMs, ct);
            var registry = (await conn.QueryAsync<RegistryRow>(new CommandDefinition(RegistrySql,
                new { ids = listed.Select(l => l.ToLowerInvariant()).ToArray() }, cancellationToken: ct))).ToList();
            var modes = registry.GroupBy(r => r.LoopId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().NormalMode, StringComparer.OrdinalIgnoreCase);
            var classes = registry.GroupBy(r => r.LoopId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().LoopClass, StringComparer.OrdinalIgnoreCase);     // CHG-415
            var duties = registry.GroupBy(r => r.LoopId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().RequiredDuty, StringComparer.OrdinalIgnoreCase);  // CHG-399
            var segments = StructureTimeline.Build(runLoops, fromMs, toMs, structures, members, modes, pairs, classes, duties);
            var context = StructureTimeline.ContextLoopIds(segments, runLoops)
                .Select(id => registry.FirstOrDefault(r => string.Equals(r.LoopId, id, StringComparison.OrdinalIgnoreCase)) is { } r
                    ? new ContextLoop(r.LoopId, r.Site, r.LoopType, device(r.LoopId), r.GridSeconds is { } g ? (int)Math.Round(g) : null, r.AssetId)
                    : new ContextLoop(id, "", "", device(id), null, null))
                .ToList();
            return new StructureTimelineInputs(segments, context);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn)
        {
            return StructureTimelineInputs.None;   // before cpm-26 (no structure tables): nothing to send, as before Phase 4
        }
    }

    public static async Task<StructureTimelineInputs> ReadAsync(NpgsqlDataSource db, IReadOnlyCollection<string> runLoops,
        long fromMs, long toMs, Func<string, string> device, CancellationToken ct)
    {
        if (runLoops.Count == 0 || toMs <= fromMs) return StructureTimelineInputs.None;
        await using var conn = await db.OpenConnectionAsync(ct);
        return await ReadAsync(conn, runLoops, fromMs, toMs, device, ct);
    }

    private static async Task<List<Row>> StructuresAsync(NpgsqlConnection conn, IEnumerable<string> loops, CancellationToken ct) =>
        (await conn.QueryAsync<Row>(new CommandDefinition(StructuresSql,
            new { ids = loops.Select(l => l.ToLowerInvariant()).Distinct().ToArray() }, cancellationToken: ct))).ToList();

    private static (List<TimelineStructure>, List<TimelineMember>) Split(List<Row> rows) =>
        (rows.GroupBy(r => r.StructureId).Select(g => g.First())
             .Select(r => new TimelineStructure(r.StructureId, r.Kind, r.Status, r.ValidFrom, r.ValidTo, r.ConfirmedAt, r.RetiredAt, r.Parameters)).ToList(),
         rows.Select(r => new TimelineMember(r.StructureId, r.LoopId, r.Role, r.OutputDrives)).ToList());

    private static async Task<List<TimelinePairRecord>> PairRecordsAsync(NpgsqlConnection conn, Guid[] ids, long toMs, CancellationToken ct)
    {
        try
        {
            var rows = await conn.QueryAsync<PairRow>(new CommandDefinition(PairRecordsSql, new { ids, toMs }, cancellationToken: ct));
            return rows.Select(r => new TimelinePairRecord(r.StructureId, r.PairRecordId,
                new EnvelopeSpeedRatio(r.Value, r.State, r.Basis, r.Reason, r.AtMs, r.InnerEventId, r.OuterEventId,
                    r.InnerModelState, r.OuterModelState))).ToList();                            // R02 M1 (CHG-394)
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return new List<TimelinePairRecord>();   // the pair table appears with the first pair record (CascadePairSchema)
        }
    }
}
