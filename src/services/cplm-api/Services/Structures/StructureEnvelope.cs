// Loop types Phase 1 (design section 3): what the per-loop metadata envelope gains. Set-based reads for a whole publish
// batch (one query each, grouped in memory) and the JSON the engine receives. No new topic, job or consumer group.
// CHG-294 (loop types Phase 3): a CASCADE membership gains "speedRatio" (the structure's newest cascade pair record, read for
// the whole batch in one query) ONLY when such a record exists, so every envelope without one stays byte-identical.
// CHG-358 (loop types Phase 5): a RATIO / SPLIT_RANGE / OVERRIDE / FEEDFORWARD membership gains "settings" (the structure's
// valid known settings, StructureSettings.ForEnvelope) after "partners" ONLY when it has some; a CASCADE membership and every
// loop without a Phase 5 membership stay byte-identical. CHG-417 (R02 L2): a CASCADE membership gains "settings" (linkBias,
// linkRateLimit, cascadeLevels) the same way, only when the structure declares a valid one.
// CHG-415 (R02 13 / 18): the loop's declared measurement kind / operation class ride the value, only when not the default.
using System.Globalization;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Structures;

public static class StructureEnvelope
{
    public const string StructureAttribute = "cplm.loop.structure";
    public const int Version = 1;

    /// <summary>One typed link of a loop (repair B2): every link the loop has, OUT when it is the from side, IN when the to side.</summary>
    public sealed record LinkEntry(string LoopId, string RelType, string Direction);

    public sealed record Partner(string LoopId, string Role);

    /// <summary>One active confirmed structure a loop belongs to, with the other members. CHG-294: <paramref name="SpeedRatio"/>
    /// = the structure's newest cascade pair record, null when it has none (then the key is not sent).</summary>
    public sealed record Membership(Guid StructureId, string Kind, string Role, string? OutputDrives, DateTime ValidFrom, IReadOnlyList<Partner> Partners,
        EnvelopeSpeedRatio? SpeedRatio = null, IReadOnlyDictionary<string, object>? Settings = null);

    public const string CascadeKind = "CASCADE";

    public const string LinksSql = """
        SELECT from_loop_id AS Loop, to_loop_id AS Other, rel_type AS RelType, 'OUT' AS Direction FROM cpm.loop_link WHERE from_loop_id = ANY(@ids)
        UNION ALL
        SELECT to_loop_id, from_loop_id, rel_type, 'IN' FROM cpm.loop_link WHERE to_loop_id = ANY(@ids)
        """;

    /// <summary>Only CONFIRMED structures whose period covers now; the partners are the structure's other members.</summary>
    public const string MembershipsSql = """
        SELECT m.loop_id AS Loop, s.structure_id AS StructureId, s.kind AS Kind, m.role AS Role, m.output_drives AS OutputDrives,
               s.valid_from AS ValidFrom, p.loop_id AS PartnerId, p.role AS PartnerRole, s.parameters::text AS Parameters
        FROM cpm.control_structure_member m
        JOIN cpm.control_structure s ON s.structure_id = m.structure_id
        LEFT JOIN cpm.control_structure_member p ON p.structure_id = m.structure_id AND p.loop_id <> m.loop_id
        WHERE m.loop_id = ANY(@ids) AND s.status = 'CONFIRMED'
          AND s.valid_from <= NOW() AND (s.valid_to IS NULL OR s.valid_to > NOW())
        """;

    public static async Task<Dictionary<string, List<LinkEntry>>> ReadLinksAsync(NpgsqlConnection conn, string[] ids)
    {
        // value tuples map by position (the registry reads do the same)
        var rows = await conn.QueryAsync<(string Loop, string Other, string RelType, string Direction)>(LinksSql, new { ids });
        return rows.GroupBy(r => r.Loop, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => SortLinks(g.Select(r => new LinkEntry(r.Other, r.RelType, r.Direction))), StringComparer.Ordinal);
    }

    public static async Task<Dictionary<string, List<Membership>>> ReadMembershipsAsync(NpgsqlConnection conn, string[] ids)
    {
        var rows = (await conn.QueryAsync<(string Loop, Guid StructureId, string Kind, string Role, string? OutputDrives, DateTime ValidFrom,
            string? PartnerId, string? PartnerRole, string? Parameters)>(MembershipsSql, new { ids })).ToList();
        var grouped = Group(rows.Select(r => (r.Loop, r.StructureId, r.Kind, r.Role, r.OutputDrives, r.ValidFrom, r.PartnerId, r.PartnerRole)));
        // CHG-358: the Phase 5 settings come from the rows already read (no extra query)
        grouped = AttachSettings(grouped, rows.GroupBy(r => r.StructureId).ToDictionary(g => g.Key, g => (g.First().Kind, g.First().Parameters)));
        // CHG-294: one more query for the batch, only when a cascade is in it
        var cascades = grouped.Values.SelectMany(l => l).Where(m => m.Kind == CascadeKind).Select(m => m.StructureId).Distinct().ToList();
        return cascades.Count == 0 ? grouped : AttachSpeedRatios(grouped, await CascadePairStore.ReadLatestAsync(conn, cascades));
    }

    /// <summary>Pure (CHG-294): each CASCADE membership gets its structure's speed ratio when one is known; the rest unchanged.</summary>
    public static Dictionary<string, List<Membership>> AttachSpeedRatios(Dictionary<string, List<Membership>> memberships,
        IReadOnlyDictionary<Guid, EnvelopeSpeedRatio> ratios)
    {
        if (ratios.Count == 0) return memberships;
        return memberships.ToDictionary(e => e.Key,
            e => e.Value.Select(m => m.Kind == CascadeKind && ratios.TryGetValue(m.StructureId, out var r) ? m with { SpeedRatio = r } : m).ToList(),
            StringComparer.Ordinal);
    }

    /// <summary>Pure (CHG-358): each membership gets its structure's valid known settings when it has some (CHG-417: a CASCADE's
    /// linkBias / linkRateLimit / cascadeLevels too); a structure without valid known settings is unchanged.</summary>
    public static Dictionary<string, List<Membership>> AttachSettings(Dictionary<string, List<Membership>> memberships,
        IReadOnlyDictionary<Guid, (string Kind, string? Parameters)> structures)
    {
        var settings = new Dictionary<Guid, Dictionary<string, object>>();
        foreach (var (id, s) in structures)
            if (StructureSettings.ForEnvelope(s.Kind, s.Parameters) is { } known) settings[id] = known;
        if (settings.Count == 0) return memberships;
        return memberships.ToDictionary(e => e.Key,
            e => e.Value.Select(m => settings.TryGetValue(m.StructureId, out var k) ? m with { Settings = k } : m).ToList(),
            StringComparer.Ordinal);
    }

    /// <summary>Pure: the flat (member x partner) rows of the memberships query grouped per loop and structure.</summary>
    public static Dictionary<string, List<Membership>> Group(
        IEnumerable<(string Loop, Guid StructureId, string Kind, string Role, string? OutputDrives, DateTime ValidFrom, string? PartnerId, string? PartnerRole)> rows)
    {
        var result = new Dictionary<string, List<Membership>>(StringComparer.Ordinal);
        foreach (var byLoop in rows.GroupBy(r => r.Loop, StringComparer.Ordinal))
        {
            result[byLoop.Key] = byLoop.GroupBy(r => r.StructureId)
                .Select(g =>
                {
                    var first = g.First();
                    var partners = g.Where(r => r.PartnerId is not null)
                        .Select(r => new Partner(r.PartnerId!, r.PartnerRole ?? ""))
                        .Distinct()
                        .OrderBy(p => p.Role, StringComparer.Ordinal).ThenBy(p => p.LoopId, StringComparer.Ordinal)
                        .ToList();
                    return new Membership(first.StructureId, first.Kind, first.Role, first.OutputDrives, first.ValidFrom, partners);
                })
                .OrderBy(m => m.Kind, StringComparer.Ordinal).ThenBy(m => m.StructureId)
                .ToList();
        }
        return result;
    }

    private static List<LinkEntry> SortLinks(IEnumerable<LinkEntry> links) =>
        links.Distinct()
            .OrderBy(l => l.Direction == "OUT" ? 0 : 1).ThenBy(l => l.RelType, StringComparer.Ordinal).ThenBy(l => l.LoopId, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The cplm.loop.evidence value: hasPeerLinks, hasStepTest and peers exactly as before, plus links (repair B2: the link
    /// type reaches the engine). peers is still the loop's outgoing links of any type plus incoming PEER links.
    /// </summary>
    public static string EvidenceJson(IReadOnlyList<string> peers, IReadOnlyList<LinkEntry> links, bool stepTest) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["hasPeerLinks"] = peers.Count > 0,
            ["hasStepTest"] = stepTest,
            ["peers"] = peers,
            ["links"] = links.Select(l => new Dictionary<string, string>
            {
                ["loopId"] = l.LoopId,
                ["relType"] = l.RelType,
                ["direction"] = l.Direction,
            }).ToList(),
        });

    /// <summary>The cplm.loop.structure value, sent for every loop: an empty memberships list (and a null normalMode) when the
    /// loop is in no active confirmed structure, so a loop that leaves one is told so. CHG-294: a CASCADE membership with a
    /// known speed ratio ends with "speedRatio" (after partners); without one the membership is exactly as before. CHG-358: a
    /// Phase 5 membership with known settings ends with "settings" (after partners); without them it is exactly as before.</summary>
    public static string StructureJson(string? normalMode, IReadOnlyList<Membership>? memberships, string? requiredDutyJson = null,
        string? loopClassJson = null)
    {
        var d = new Dictionary<string, object?>
        {
            ["version"] = Version,
            ["normalMode"] = string.IsNullOrWhiteSpace(normalMode) ? null : normalMode.Trim().ToUpperInvariant(),
        };
        // CHG-420 (R02 D10): the required duty only when declared, so every other loop's value is exactly as before
        if (RequiredDuties.View("", requiredDutyJson).Kind is not null)
            d["requiredDuty"] = System.Text.Json.Nodes.JsonNode.Parse(requiredDutyJson!);
        // CHG-415 (R02 13 / 18): a declared measurement kind / operation class only when not the default (DIRECT / CONTINUOUS)
        var (measurementKind, operationClass) = LoopClasses.Declared(loopClassJson);
        if (measurementKind is not null) d[LoopClasses.MeasurementKindKey] = measurementKind;
        if (operationClass is not null) d[LoopClasses.OperationClassKey] = operationClass;
        d["memberships"] = (memberships ?? Array.Empty<Membership>()).Select(MembershipJson).ToList();
        return JsonSerializer.Serialize(d);
    }

    private static Dictionary<string, object?> MembershipJson(Membership m)
    {
        var d = new Dictionary<string, object?>
        {
            ["structureId"] = m.StructureId.ToString(),
            ["kind"] = m.Kind,
            ["role"] = m.Role,
            ["outputDrives"] = m.OutputDrives,
            ["validFrom"] = IsoUtc(m.ValidFrom),
            ["partners"] = m.Partners.Select(p => new Dictionary<string, string> { ["loopId"] = p.LoopId, ["role"] = p.Role }).ToList(),
        };
        if (m.Settings is { Count: > 0 } s) d["settings"] = s;            // CHG-358; CHG-417: a CASCADE's link settings too
        if (m.SpeedRatio is { } r && m.Kind == CascadeKind) d["speedRatio"] = r.ToJsonObject();   // CHG-294
        return d;
    }

    public static Dictionary<string, string> StructureParameter(string? normalMode, IReadOnlyList<Membership>? memberships,
        string? requiredDutyJson = null, string? loopClassJson = null) => new()
    {
        ["name"] = StructureAttribute,
        ["value"] = StructureJson(normalMode, memberships, requiredDutyJson, loopClassJson),
    };

    /// <summary>"2026-12-18T00:00:00Z": UTC, no trailing zero fractions.</summary>
    public static string IsoUtc(DateTime t)
    {
        var utc = t.Kind switch
        {
            DateTimeKind.Utc => t,
            DateTimeKind.Local => t.ToUniversalTime(),
            _ => DateTime.SpecifyKind(t, DateTimeKind.Utc),
        };
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
    }
}
