using System.Text.Json;

namespace Traverse.CplmApi.Data;

/// <summary>
/// CHG-377 (loop types Phase 6B round 2a, Performance): the loop-type keys of a fleet heatmap row - the compact cascade copy (the
/// window summary's, GateMatrixCascade.Compact: role, partner, state, closed share, cause, counted-on), the loop's declared normal
/// mode and the window's time in it; plus <c>own_diagnosis</c> (the loop's own finding while its problem is counted on the partner). Each is null when absent, and the API writes no null key, so a loop outside a cascade and
/// without a declared normal mode keeps exactly the row it had (the parity rule). Pure.
/// </summary>
public static class HeatmapLoopTypes
{
    /// <summary>The compact cascade copy of a stored cascade object (text), or null.</summary>
    public static Dictionary<string, object?>? Cascade(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var c = GateMatrixCascade.Compact(doc.RootElement.Clone());
            // the loop's own finding, kept while its problem is counted on the partner (the row's tooltip names it)
            if (c is not null && doc.RootElement.TryGetProperty("own_diagnosis", out var own) && own.ValueKind == JsonValueKind.String)
                c["own_diagnosis"] = own.GetString();
            return c;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The declared normal mode (AUT / CAS / RCAS / MAN), upper case, or null.</summary>
    public static string? Mode(string? declared) => string.IsNullOrWhiteSpace(declared) ? null : declared.Trim().ToUpperInvariant();

    /// <summary>A finite share, or null.</summary>
    public static double? Pct(object? v) => v switch
    {
        double d when double.IsFinite(d) => d,
        float f when float.IsFinite(f) => f,
        decimal m => (double)m,
        _ => null,
    };
}
