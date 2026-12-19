// Loop types Phase 4 (CHG-343): a Loop Events episode of a cascade pair problem. The engine counts each pair problem once, on
// one loop (cascade.counted_on_loop_id); that loop's episode carries the pair (structure, cause, cause loop, affected loop,
// partner), and the affected loop's episode list shows it too. A standalone verdict has no cascade object, so it never
// carries a stamp and its episodes are written exactly as before.
using System.Text.Json;

namespace Traverse.CplmApi.Services;

/// <summary>CHG-343: the pair problem an episode is counted for (columns structure_id, pair_cause, cause_loop_id,
/// affected_loop_ids = [AffectedLoopId], partner_loop_id of analytics.cplm_event_frames). A record of plain values, so two
/// frame states compare by value (the backfill episode rebuild compares them).</summary>
public sealed record PairStamp(Guid StructureId, string? Cause, string? CauseLoopId, string? AffectedLoopId, string? PartnerLoopId)
{
    /// <summary>The stamp of a fused verdict's cascade object: only when the pair has a problem and it is counted on
    /// <paramref name="loopId"/> (any casing); null otherwise, and for anything that is not such an object.</summary>
    public static PairStamp? FromCascade(JsonElement cascade, string loopId)
    {
        if (cascade.ValueKind != JsonValueKind.Object) return null;
        if (!cascade.TryGetProperty("problem_exists", out var p) || p.ValueKind != JsonValueKind.True) return null;
        if (!string.Equals(S(cascade, "counted_on_loop_id"), loopId, StringComparison.OrdinalIgnoreCase)) return null;
        if (!Guid.TryParse(S(cascade, "structure_id"), out var structureId)) return null;
        return new PairStamp(structureId, S(cascade, "cause"), S(cascade, "cause_loop_id"), S(cascade, "affected_loop_id"),
            S(cascade, "partner_loop_id"));
    }

    /// <summary>The affected_loop_ids column value (null without an affected loop).</summary>
    public string[]? AffectedLoopIds => string.IsNullOrWhiteSpace(AffectedLoopId) ? null : new[] { AffectedLoopId };

    /// <summary>A stamp from the stored columns; null when the row has no structure_id (every standalone episode).</summary>
    public static PairStamp? FromColumns(Guid? structureId, string? cause, string? causeLoopId, string[]? affected, string? partner) =>
        structureId is { } id ? new PairStamp(id, cause, causeLoopId, affected is { Length: > 0 } a ? a[0] : null, partner) : null;

    private static string? S(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
