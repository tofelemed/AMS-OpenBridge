// CHG-357 (loop types Phase 5: ratio, split range, override, feedforward): the known structure-level settings (the
// structure's "parameters" object) per kind, as one pure class used by the save rules, the readiness check and (CHG-358) the
// engine envelope. Any object is still accepted; only the keys of the contract's "settings" block are checked:
//   RATIO        ratio (> 0), ratioLowWildFlow (>= 0)
//   SPLIT_RANGE  aClosedAt, aOpenAt, bClosedAt, bOpenAt (0..100, closed != open per valve), splitDeadBand (0..10)
//   OVERRIDE     selector (LOW or HIGH, stored upper case)
//   FEEDFORWARD  none
// CASCADE has no known settings: its parameters are stored and sent exactly as before.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Structures;

public static class StructureSettings
{
    public const string Ratio = "ratio", RatioLowWildFlow = "ratioLowWildFlow";
    public const string AClosedAt = "aClosedAt", AOpenAt = "aOpenAt", BClosedAt = "bClosedAt", BOpenAt = "bOpenAt", SplitDeadBand = "splitDeadBand";
    public const string Selector = "selector";

    /// <summary>The known keys per kind, in the order the engine envelope writes them (the contract's order).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> KnownKeys = new Dictionary<string, string[]>
    {
        ["RATIO"] = new[] { Ratio, RatioLowWildFlow },
        ["SPLIT_RANGE"] = new[] { AClosedAt, AOpenAt, BClosedAt, BOpenAt, SplitDeadBand },
        ["OVERRIDE"] = new[] { Selector },
        ["FEEDFORWARD"] = Array.Empty<string>(),
    };

    /// <summary>The split points: all four are needed before a split range can be confirmed.</summary>
    public static readonly string[] SplitPoints = { AClosedAt, AOpenAt, BClosedAt, BOpenAt };

    public static readonly string[] Selectors = { "LOW", "HIGH" };

    /// <summary>
    /// Checks the known keys of <paramref name="kind"/> in a settings object and adds a plain sentence per problem. Returns
    /// the settings JSON to store: the raw text as sent, except that a valid selector is written upper case.
    /// </summary>
    public static string Check(string kind, JsonElement settings, List<string> problems)
    {
        var raw = settings.GetRawText();
        if (settings.ValueKind != JsonValueKind.Object || !KnownKeys.ContainsKey(kind)) return raw;
        switch (kind)
        {
            case "RATIO":
                if (Has(settings, Ratio, out var r) && !(Num(r) is > 0)) problems.Add("The ratio must be a number above 0.");
                if (Has(settings, RatioLowWildFlow, out var low) && !(Num(low) is >= 0))
                    problems.Add("The very low wild flow limit must be a number, 0 or more.");
                break;
            case "SPLIT_RANGE":
                var points = new Dictionary<string, double>();
                foreach (var key in SplitPoints)
                {
                    if (!Has(settings, key, out var v)) continue;
                    if (Num(v) is { } n and >= 0 and <= 100) points[key] = n;
                    else problems.Add($"{PointWord(key)} must be a number from 0 to 100 (% of the controller output).");
                }
                foreach (var (closed, open, valve) in new[] { (AClosedAt, AOpenAt, "A"), (BClosedAt, BOpenAt, "B") })
                    if (points.TryGetValue(closed, out var c) && points.TryGetValue(open, out var o) && c == o)
                        problems.Add($"Valve {valve} cannot be closed and fully open at the same output.");
                if (Has(settings, SplitDeadBand, out var band) && !(Num(band) is >= 0 and <= 10))
                    problems.Add("The split dead band must be a number from 0 to 10.");
                break;
            case "OVERRIDE":
                if (!Has(settings, Selector, out var sel)) break;
                var word = sel.ValueKind == JsonValueKind.String ? sel.GetString()!.Trim().ToUpperInvariant() : null;
                if (word is null || !Selectors.Contains(word)) { problems.Add("The selector must be LOW or HIGH."); break; }
                if (sel.GetString() != word)
                {
                    var node = JsonNode.Parse(raw)!.AsObject();
                    node[Selector] = word;
                    return node.ToJsonString();
                }
                break;
        }
        return raw;
    }

    /// <summary>
    /// CHG-358: the known settings of a Phase 5 structure that are present and valid, in contract order (numbers as numbers,
    /// the selector as an upper-case string); null when there are none, or for CASCADE and any other kind (the key is then
    /// not sent, so those envelopes stay byte-identical). An invalid stored value is left out, never sent.
    /// </summary>
    public static Dictionary<string, object>? ForEnvelope(string kind, string? parametersJson)
    {
        if (kind == StructureKinds.Cascade || !KnownKeys.TryGetValue(kind, out var keys) || keys.Length == 0) return null;
        var values = Known(kind, parametersJson);
        if (values.Count == 0) return null;
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var key in keys)
            if (values.TryGetValue(key, out var v)) result[key] = v;
        return result;
    }

    /// <summary>The valid known settings of a kind (unordered): a number per numeric key, the selector as LOW / HIGH.</summary>
    public static Dictionary<string, object> Known(string kind, string? parametersJson)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        if (!KnownKeys.TryGetValue(kind, out var keys) || keys.Length == 0 || string.IsNullOrWhiteSpace(parametersJson)) return result;
        JsonElement root;
        try { root = JsonDocument.Parse(parametersJson).RootElement; }
        catch (JsonException) { return result; }
        if (root.ValueKind != JsonValueKind.Object) return result;
        foreach (var key in keys)
        {
            if (!Has(root, key, out var v)) continue;
            if (key == Selector)
            {
                var word = v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim().ToUpperInvariant() : null;
                if (word is not null && Selectors.Contains(word)) result[key] = word;
                continue;
            }
            if (Num(v) is { } n && ValidNumber(key, n)) result[key] = n;
        }
        // a valve whose closed and open points are equal has no usable split: neither point is sent
        foreach (var (closed, open) in new[] { (AClosedAt, AOpenAt), (BClosedAt, BOpenAt) })
            if (result.TryGetValue(closed, out var c) && result.TryGetValue(open, out var o) && (double)c == (double)o)
            { result.Remove(closed); result.Remove(open); }
        return result;
    }

    private static bool ValidNumber(string key, double n) => key switch
    {
        Ratio => n > 0,
        RatioLowWildFlow => n >= 0,
        SplitDeadBand => n is >= 0 and <= 10,
        AClosedAt or AOpenAt or BClosedAt or BOpenAt => n is >= 0 and <= 100,
        _ => false,
    };

    internal static string PointWord(string key) => key switch
    {
        AClosedAt => "Valve A closed point",
        AOpenAt => "Valve A open point",
        BClosedAt => "Valve B closed point",
        BOpenAt => "Valve B open point",
        _ => key,
    };

    private static bool Has(JsonElement obj, string key, out JsonElement value) =>
        obj.TryGetProperty(key, out value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static double? Num(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
}
