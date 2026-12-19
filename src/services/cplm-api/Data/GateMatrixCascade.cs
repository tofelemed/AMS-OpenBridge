using System.Text.Json;

namespace Traverse.CplmApi.Data;

/// <summary>
/// Loop types Phase 4 (CHG-350): what a window row says about the loop's cascade role and its declared normal mode, for the
/// windows CSV / JSON export and the evidence package the UI builds from the gate matrix. Added ONLY when the fused verdict's
/// payload carries them (`cascade` for a confirmed cascade member, `normal_mode` / `normal_mode_pct` for a loop that declares a
/// normal mode), so every other loop's matrix keeps exactly its keys.
/// </summary>
public static class GateMatrixCascade
{
    public static readonly string[] Keys = { "cascade", "normalMode", "normalModePct" };

    /// <summary>Adds `cascade` {structureId, role, partnerLoopId, dominantState, closedShare, cause, causeLoopId, affectedLoopId,
    /// countedOnLoopId, ownDiagnosis, ownExclusion}, `normalMode` and `normalModePct` when the payload has them.</summary>
    public static void AddTo(Dictionary<string, object?> matrix, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return;
        if (payload.TryGetProperty("cascade", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            var shares = c.TryGetProperty("state_shares", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;
            matrix["cascade"] = new Dictionary<string, object?>
            {
                ["structureId"] = Str(c, "structure_id"),
                ["role"] = Str(c, "role"),
                ["partnerLoopId"] = Str(c, "partner_loop_id"),
                ["dominantState"] = Str(c, "dominant_state"),
                ["closedShare"] = Num(shares, "CLOSED"),
                ["cause"] = Str(c, "cause"),
                ["causeLoopId"] = Str(c, "cause_loop_id"),
                ["affectedLoopId"] = Str(c, "affected_loop_id"),
                ["countedOnLoopId"] = Str(c, "counted_on_loop_id"),
                ["ownDiagnosis"] = Str(c, "own_diagnosis"),
                ["ownExclusion"] = Str(c, "own_exclusion"),
            };
        }
        if (payload.TryGetProperty("normal_mode", out var mode) && mode.ValueKind == JsonValueKind.String)
            matrix["normalMode"] = mode.GetString();
        if (payload.TryGetProperty("normal_mode_pct", out _)) matrix["normalModePct"] = Num(payload, "normal_mode_pct");
    }

    /// <summary>The summary projection carries the same keys as the full matrix it is cut from, when the full one has them.</summary>
    public static Dictionary<string, object?> WithCascadeOf(this Dictionary<string, object?> summary, Dictionary<string, object?> full)
    {
        foreach (var key in Keys)
            if (full.TryGetValue(key, out var v)) summary[key] = v;
        return summary;
    }

    private static string? Str(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static double? Num(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number
        && p.TryGetDouble(out var v) && double.IsFinite(v) ? v : null;
}
