using System.Text.Json;

namespace Traverse.CplmApi.Data;

/// <summary>
/// Loop types: the cascade and normal-mode fields of a stored gate row.
/// CHG-330 (Phase 6B) - the screens read the engine's <c>cascade</c> object as stored (the Window Inspector, the Workbench
/// and Calculations show its measures and their inputs) and a compact copy on the window summary (state, closed share,
/// role, partner, cause) so a list of windows stays small.
/// CHG-350 (Phase 4) - the keys are added ONLY when the payload carries them (<c>cascade</c> on a confirmed cascade member,
/// <c>normal_mode</c> / <c>normal_mode_pct</c> on a loop that declares a normal mode), so every other loop's matrix, summary
/// and export keep exactly their keys (the parity rule). Pure.
/// </summary>
public static class GateMatrixCascade
{
    public static readonly string[] Keys =
    {
        "cascade", "normalMode", "normalModePct", "structure",
        // CHG-427 (R02 screens pass-through): eligibility, normal-mode detail, time-weighted basis, slave-demand meaning, health lanes
        "eligibility", "normalModeDetail", "statBasis", "observedTimeS", "opTravelMeaning", "healthLanes",
    };

    /// <summary>The fields a window list needs; everything else stays on the full matrix.</summary>
    private static readonly string[] CompactFields =
    {
        "structure_id", "role", "partner_loop_id", "master_loop_id", "slave_loop_id", "dominant_state",
        "problem_exists", "cause", "cause_loop_id", "affected_loop_id", "counted_on_loop_id", "own_exclusion",
        "unresolved", // CHG-427: R02 M3 - the cause is a candidate, not decided
    };

    /// <summary>Adds the stored cascade object, <c>normalMode</c> and <c>normalModePct</c> when the payload has them.</summary>
    public static void AddTo(Dictionary<string, object?> matrix, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return;
        if (Full(payload) is { } cascade) matrix["cascade"] = cascade;
        // CHG-384 (loop types Phase 6B round 2b): the engine's Phase 5 structure object (ratio / split range / override /
        // feedforward member), as stored, only when the payload has one (parity: every other row keeps its keys)
        if (payload.TryGetProperty("structure", out var st) && st.ValueKind == JsonValueKind.Object) matrix["structure"] = st.Clone();
        if (NormalMode(payload) is { } mode) matrix["normalMode"] = mode;
        if (payload.TryGetProperty("normal_mode_pct", out _)) matrix["normalModePct"] = Num(payload, "normal_mode_pct");
        // CHG-427 (R02): each only when it carries something, so a row without it keeps exactly its keys (parity rule)
        if (NonEmptyObject(payload, "eligibility") is { } el) matrix["eligibility"] = el;
        if (NonEmptyObject(payload, "normal_mode_detail") is { } nd) matrix["normalModeDetail"] = nd;
        if (Str(payload, "stat_basis") is { } sb)
        {
            matrix["statBasis"] = sb;
            matrix["observedTimeS"] = Num(payload, "observed_time_s");
        }
        if (Str(payload, "op_travel_meaning") is { } otm) matrix["opTravelMeaning"] = otm;
        if (payload.TryGetProperty("health_lanes", out var hl) && hl.ValueKind == JsonValueKind.Object
            && hl.TryGetProperty("configured", out var cf) && cf.ValueKind == JsonValueKind.True) matrix["healthLanes"] = hl.Clone();
    }

    /// <summary>The summary carries the compact cascade copy and the normal-mode keys, only when the full matrix has them.</summary>
    public static Dictionary<string, object?> WithCascadeOf(this Dictionary<string, object?> summary, Dictionary<string, object?> full)
    {
        if (full.TryGetValue("cascade", out var c) && c is JsonElement cascade) summary["cascade"] = Compact(cascade);
        foreach (var key in new[] { "normalMode", "normalModePct", "eligibility", "opTravelMeaning" }) // CHG-427: + small R02 keys
            if (full.TryGetValue(key, out var v)) summary[key] = v;
        return summary;
    }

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
        var shares = c.TryGetProperty("state_shares", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;
        o["closed_share"] = Num(shares, "CLOSED");
        return o;
    }

    /// <summary>The declared normal mode the window was judged against (AUT / CAS / ...), or null.</summary>
    public static string? NormalMode(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("normal_mode", out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() : null;

    private static JsonElement? NonEmptyObject(JsonElement e, string n) =>
        e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Object && p.EnumerateObject().Any() ? p.Clone() : null;

    private static string? Str(JsonElement e, string n) =>
        e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static double? Num(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number
        && p.TryGetDouble(out var v) && double.IsFinite(v) ? v : null;
}
