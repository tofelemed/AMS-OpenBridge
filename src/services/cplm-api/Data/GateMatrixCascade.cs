using System.Text.Json;

namespace Traverse.CplmApi.Data;

/// <summary>
/// CHG-330 (loop types Phase 6B): the loop-type fields of a stored gate row, for the screens. The engine (Phase 2, CHG-264..270)
/// writes a <c>cascade</c> object on the long result and the fused verdict of a confirmed cascade member only, and
/// <c>normal_mode</c> on a loop with a declared normal mode; both are absent on every other loop (the parity rule), so both
/// are served as null there. The full matrix carries the cascade object as stored (the Window Inspector, the Workbench and
/// Calculations show its measures and their inputs); the window summary carries a compact copy - the state, the closed
/// share, the role, the partner and the cause - so a list of windows (Historical's cascade band) stays small. Pure.
/// </summary>
public static class GateMatrixCascade
{
    /// <summary>The fields a window list needs; everything else stays on the full matrix.</summary>
    private static readonly string[] CompactFields =
    {
        "structure_id", "role", "partner_loop_id", "master_loop_id", "slave_loop_id", "dominant_state",
        "problem_exists", "cause", "cause_loop_id", "affected_loop_id", "counted_on_loop_id", "own_exclusion",
    };

    /// <summary>The stored cascade object, or null when the row has none.</summary>
    public static JsonElement? Full(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("cascade", out var c) && c.ValueKind == JsonValueKind.Object
            ? c.Clone() : null;

    /// <summary>The compact copy of a full cascade object for the window summary (closed share from state_shares.CLOSED), or null.</summary>
    public static Dictionary<string, object?>? Compact(JsonElement? cascade)
    {
        if (cascade is not { ValueKind: JsonValueKind.Object } c) return null;
        var o = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var f in CompactFields)
        {
            if (!c.TryGetProperty(f, out var v)) continue;
            o[f] = v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }
        o["closed_share"] = c.TryGetProperty("state_shares", out var s) && s.ValueKind == JsonValueKind.Object
            && s.TryGetProperty("CLOSED", out var cl) && cl.ValueKind == JsonValueKind.Number && cl.TryGetDouble(out var d)
            && !double.IsNaN(d) && !double.IsInfinity(d) ? d : null;
        return o;
    }

    /// <summary>The declared normal mode the window was judged against (AUT / CAS / ...), or null.</summary>
    public static string? NormalMode(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("normal_mode", out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() : null;
}
