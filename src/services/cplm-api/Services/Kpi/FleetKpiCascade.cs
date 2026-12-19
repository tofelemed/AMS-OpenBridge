// Loop types Phase 4 (CHG-341 "Cascade open", CHG-342 one problem per pair): the cascade part of the Overview KPIs. Every rule
// here starts from "the window carries a cascade object", so a loop outside a confirmed cascade is classified, counted and
// listed exactly as before. The engine's pair attribution (cascade.counted_on_loop_id, EXCLUDED_COUNTED_ON_PARTNER) is the one
// source of "one problem per pair"; nothing here deduplicates a second time.
using System.Text.Json;

namespace Traverse.CplmApi.Services.Kpi;

public static class FleetKpiCascade
{
    /// <summary>CHG-341: the cascades that should be closed and were open (one per cascade, on its representative row).</summary>
    public const string OpenKey = "cascade-open";
    /// <summary>CHG-342: affected loops of a pair problem counted on the partner loop (EXCLUDED_COUNTED_ON_PARTNER).</summary>
    public const string CountedKey = "counted-on-partner";
    public const string CountedReason = "COUNTED_ON_PARTNER";
    public const string CountedDiagnosis = "EXCLUDED_COUNTED_ON_PARTNER";

    /// <summary>The cascade object as FleetKpiSql reads it (payload.cascade without state_segments); null = not a member.</summary>
    public static KpiCascade? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var c = doc.RootElement;
            if (c.ValueKind != JsonValueKind.Object) return null;
            var shares = c.TryGetProperty("state_shares", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;
            return new KpiCascade
            {
                StructureId = Str(c, "structure_id"), Role = Str(c, "role"), PartnerLoopId = Str(c, "partner_loop_id"),
                MasterLoopId = Str(c, "master_loop_id"), SlaveLoopId = Str(c, "slave_loop_id"), DominantState = Str(c, "dominant_state"),
                ClosedShare = Num(shares, "CLOSED"), UnknownShare = Num(shares, "UNKNOWN"),
                ProblemExists = c.TryGetProperty("problem_exists", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? p.GetBoolean() : null,
                Cause = Str(c, "cause"), CauseLoopId = Str(c, "cause_loop_id"), AffectedLoopId = Str(c, "affected_loop_id"),
                CountedOnLoopId = Str(c, "counted_on_loop_id"), OwnDiagnosis = Str(c, "own_diagnosis"), OwnExclusion = Str(c, "own_exclusion"),
            };
        }
        catch (JsonException) { return null; }
    }

    /// <summary>CHG-341: measured = a fresh window with a cascade object and a closed-when-required share; open = that share below
    /// <see cref="KpiThresholds.CascadeClosedMin"/>.</summary>
    public static (bool Measured, bool Open) Measure(KpiLoopRow r, bool fresh, KpiThresholds t) =>
        fresh && r.Cascade is not null && ClosedWhenRequired(r) is { } k ? (true, k < t.CascadeClosedMin) : (false, false);

    /// <summary>
    /// CHG-420 (SME review R02 15.2, E15, D10): "should be closed" needs the loop's declared required duty. With it: the closed
    /// share of the required-and-known time - the engine's duty share (normal_mode_detail.required_pct) when the loop declares
    /// its normal mode, else, for a duty of ALWAYS, the pair's closed share of the known time. Without a duty (plant item D10
    /// pending), or with no required-known time: null - the known state time is shown, no verdict is made.
    /// </summary>
    public static double? ClosedWhenRequired(KpiLoopRow r)
    {
        if (r.Cascade is null || r.NormalModeDetail is not { DutyDeclared: true } d) return null;
        if (d.RequiredPct is { } p) return p;
        return string.Equals(d.RequiredDuty, "ALWAYS", StringComparison.OrdinalIgnoreCase) ? r.Cascade.ClosedOfKnown : null;
    }

    /// <summary>
    /// CHG-341: one row per cascade counts it - the SLAVE's row, else (the slave not in this list) the MASTER's: among the rows
    /// whose own cascade object names the structure, a SLAVE row wins, else the first. Every member row gets CascadeCounted set
    /// to whether it is that row; a list without a cascade member is returned as it is.
    /// </summary>
    public static IReadOnlyList<KpiLoop> Mark(IReadOnlyList<KpiLoop> loops)
    {
        if (!loops.Any(l => l.Row.Cascade?.StructureId is not null)) return loops;
        var chosen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < loops.Count; i++)
        {
            if (loops[i].Row.Cascade is not { StructureId: { } sid } c) continue;
            if (!chosen.TryGetValue(sid, out var at)) chosen[sid] = i;
            else if (IsSlave(c.Role) && !IsSlave(loops[at].Row.Cascade!.Role)) chosen[sid] = i;
        }
        var reps = chosen.Values.ToHashSet();
        return loops.Select((l, i) => l.Row.Cascade?.StructureId is null ? l : l with { CascadeCounted = reps.Contains(i) }).ToList();
    }

    private static bool IsSlave(string? role) => string.Equals(role, "SLAVE", StringComparison.OrdinalIgnoreCase);

    /// <summary>CHG-342 / CHG-350: the `pair` object of a cascade member's drill-down row (null for any other loop).</summary>
    public static Dictionary<string, object?>? Pair(KpiLoopRow r)
    {
        if (r.Cascade is not { } c) return null;
        var pair = new Dictionary<string, object?>
        {
            ["structureId"] = c.StructureId,
            ["role"] = c.Role,
            ["partnerLoopId"] = c.PartnerLoopId,
            ["dominantState"] = c.DominantState,
            ["closedShare"] = c.ClosedShare,
            ["openShare"] = c.OpenShare,
            ["unknownShare"] = c.UnknownShare,
            ["closedOfKnown"] = c.ClosedOfKnown,
            ["problemExists"] = c.ProblemExists,
            ["cause"] = c.Cause,
            ["causeLoopId"] = c.CauseLoopId,
            ["affectedLoopId"] = c.AffectedLoopId,
            ["countedOnLoopId"] = c.CountedOnLoopId,
            ["countedHere"] = c.CountedOnLoopId is { } on && string.Equals(on, r.LoopId, StringComparison.OrdinalIgnoreCase),
            ["ownDiagnosis"] = c.OwnDiagnosis,
            ["ownExclusion"] = c.OwnExclusion,
            ["normalMode"] = r.NormalMode,
            ["normalModePct"] = r.NormalModePct,
        };
        // CHG-420: only with a declared duty and some required-known time; otherwise the key is left out (the pair as before)
        if (ClosedWhenRequired(r) is { } required) pair["closedWhenRequired"] = required;
        return pair;
    }

    /// <summary>CHG-420: an anonymous row object with the extra keys whose values are not null (null ones left out); the row
    /// itself when there are none, so its JSON cannot change.</summary>
    public static object WithKeys(object row, params (string Key, object? Value)[] extra)
    {
        if (extra.All(e => e.Value is null)) return row;
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in row.GetType().GetProperties())
            if (p.GetValue(row) is { } v) d[p.Name] = v;
        foreach (var (k, v) in extra)
            if (v is not null) d[k] = v;
        return d;
    }

    /// <summary>
    /// An anonymous row object with one more key, for cascade members only: the object's properties in declaration order
    /// (null ones left out, as the API's serializer leaves them out), then <paramref name="key"/>. Every other row stays the
    /// very object it was, so its JSON cannot change.
    /// </summary>
    public static Dictionary<string, object?> WithKey(object row, string key, object? value)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in row.GetType().GetProperties())
            if (p.GetValue(row) is { } v) d[p.Name] = v;
        d[key] = value;
        return d;
    }

    private static string? Str(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static double? Num(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number
        && p.TryGetDouble(out var v) && double.IsFinite(v) ? v : null;
}
