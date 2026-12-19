// Loop types Phase 4 (CHG-349): one stored window of a loop seen as a cascade pair - for Replay, the Window Inspector and
// Calculations. The loop's own fused verdict at that window end, the partner's at the same end, the structure in force then
// (StructureTimeline's rule) and the cascade object verbatim with its state timeline. Pure: the controller reads, this shapes.
using System.Text.Json;

namespace Traverse.CplmApi.Services.Structures;

/// <summary>A stored gate row at one window end (LIVE first, else the newest of any purpose); CascadeJson = payload.cascade.</summary>
public sealed record CascadeWindowRow(string LoopId, DateTime WindowStart, DateTime WindowEnd, string? Diagnosis, string? CascadeJson,
    string? NormalMode, double? NormalModePct);

public sealed record CascadeWindowMember(string LoopId, string Role, string? OutputDrives, string? DisplayName);

/// <summary>A structure the loop belongs to (ever confirmed), with its members.</summary>
public sealed record CascadeWindowStructure(TimelineStructure Structure, string Name, IReadOnlyList<CascadeWindowMember> Members);

public static class CascadeWindowView
{
    public const string NotACascadeMember = "NOT_A_CASCADE_MEMBER";
    public const string NoWindow = "NO_WINDOW";
    /// <summary>The loop was a member then and the window exists, but its row carries no cascade object (written before Phase 2,
    /// or the engine had no pair result for it).</summary>
    public const string NoPairResult = "NO_PAIR_RESULT";

    /// <summary>The structure in force at the window's last instant (windowEnd - 1 ms): the one the row's cascade object names,
    /// else a CASCADE, else the first; null when none was.</summary>
    public static CascadeWindowStructure? StructureAt(IReadOnlyList<CascadeWindowStructure> structures, DateTime windowEnd, string? cascadeStructureId)
    {
        var at = new DateTimeOffset(DateTime.SpecifyKind(windowEnd, DateTimeKind.Utc)).ToUnixTimeMilliseconds() - 1;
        var live = structures.Where(s => StructureTimeline.InForce(s.Structure) is { } iv && iv.From <= at && (iv.To is null || iv.To > at)).ToList();
        return live.FirstOrDefault(s => string.Equals(s.Structure.StructureId.ToString(), cascadeStructureId, StringComparison.OrdinalIgnoreCase))
               ?? live.FirstOrDefault(s => s.Structure.Kind == StructureEnvelope.CascadeKind)
               ?? live.FirstOrDefault();
    }

    /// <summary>The response body (every key present, null when unknown): see CpmCascadeWindowController.</summary>
    public static Dictionary<string, object?> Build(string loopId, string windowKind, DateTime windowEnd, CascadeWindowRow? own,
        IReadOnlyList<CascadeWindowStructure> structures, Func<string, CascadeWindowRow?> partnerRow, Func<string, string?> displayName)
    {
        var cascade = Parse(own?.CascadeJson);
        var structure = StructureAt(structures, windowEnd, Str(cascade, "structure_id"));
        var me = structure?.Members.FirstOrDefault(m => string.Equals(m.LoopId, loopId, StringComparison.OrdinalIgnoreCase));
        var partnerId = Str(cascade, "partner_loop_id")
                        ?? structure?.Members.FirstOrDefault(m => !string.Equals(m.LoopId, loopId, StringComparison.OrdinalIgnoreCase))?.LoopId;
        var reason = structure is null && cascade is null ? NotACascadeMember : own is null ? NoWindow : cascade is null ? NoPairResult : null;
        object? segments = cascade is { } c && c.TryGetProperty("state_segments", out var seg) && seg.ValueKind == JsonValueKind.Array ? seg : null;
        return new Dictionary<string, object?>
        {
            ["loopId"] = own?.LoopId ?? loopId,
            ["windowKind"] = windowKind,
            ["windowStart"] = own?.WindowStart,
            ["windowEnd"] = windowEnd,
            ["reason"] = reason,
            ["role"] = Str(cascade, "role") ?? me?.Role,
            ["structure"] = structure is null ? null : StructureJson(structure),
            ["partner"] = partnerId is null ? null : PartnerJson(partnerId, partnerRow(partnerId), displayName),
            ["cascade"] = cascade,
            ["stateSegments"] = segments,
            ["stateSegmentsTruncated"] = cascade is { } t ? t.TryGetProperty("state_segments_truncated", out var tr) && tr.ValueKind == JsonValueKind.True : null,
            ["normalMode"] = own?.NormalMode,
            ["normalModePct"] = own?.NormalModePct,
        };
    }

    private static Dictionary<string, object?> StructureJson(CascadeWindowStructure s) => new()
    {
        ["structureId"] = s.Structure.StructureId,
        ["kind"] = s.Structure.Kind,
        ["name"] = s.Name,
        ["status"] = s.Structure.Status,
        ["validFrom"] = s.Structure.ValidFrom,
        ["validTo"] = s.Structure.ValidTo,
        ["members"] = s.Members.Select(m => new Dictionary<string, object?>
        {
            ["loopId"] = m.LoopId, ["role"] = m.Role, ["outputDrives"] = m.OutputDrives, ["displayName"] = m.DisplayName,
        }).ToList(),
    };

    private static Dictionary<string, object?> PartnerJson(string partnerId, CascadeWindowRow? row, Func<string, string?> displayName)
    {
        var cascade = Parse(row?.CascadeJson);
        return new Dictionary<string, object?>
        {
            ["loopId"] = row?.LoopId ?? partnerId,
            ["displayName"] = displayName(partnerId),
            ["windowEnd"] = row?.WindowEnd,
            ["diagnosis"] = row?.Diagnosis,
            ["ownExclusion"] = Str(cascade, "own_exclusion"),
            ["normalMode"] = row?.NormalMode,
            ["normalModePct"] = row?.NormalModePct,
        };
    }

    private static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? Str(JsonElement? e, string n) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
