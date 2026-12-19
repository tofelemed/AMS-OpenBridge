// CHG-357 (loop types Phase 5: ratio, split range, override, feedforward): the known structure-level settings (the
// structure's "parameters" object) per kind, as one pure class used by the save rules, the readiness check and (CHG-358) the
// engine envelope. Any object is still accepted; only the keys of the contract's "settings" block are checked:
//   RATIO        ratio (> 0), ratioLowWildFlow (>= 0)
//                R02 B: ratioBias (any number), ratioBasis (MASS / VOLUME / MOLAR), ratioConversion (> 0), wildDensity +
//                controlledDensity (> 0, both or neither), ratioSpLow < ratioSpHigh (numbers), reverseFlow (EXCLUDE / ALLOW)
//   SPLIT_RANGE  aClosedAt, aOpenAt, bClosedAt, bOpenAt (0..100, closed != open per valve), splitDeadBand (0..10)
//                R02 B: aAvailable, bAvailable (true / false), vpBranch (names one of the valves), branches (2..8 valves
//                {name, closedAt, openAt, available}, used instead of the A / B points, never together with them)
//   OVERRIDE     selector (LOW or HIGH, stored upper case)
//   FEEDFORWARD  none
//   CASCADE      CHG-417 (R02 L2): linkBias (any number, slave SP unit), linkRateLimit (> 0, slave SP unit per second);
//                CHG-415 (R02 18): cascadeLevels (whole number 2..6; above 2 = a multi-stage cascade, not supported yet)
// A CASCADE without any of those keys is stored and sent exactly as before. The checks themselves live in
// StructureSettingsReader (one reader for both the save check and the valid values, so the two can never disagree).
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Structures;

public static class StructureSettings
{
    public const string Ratio = "ratio", RatioLowWildFlow = "ratioLowWildFlow";
    public const string RatioBias = "ratioBias", RatioBasis = "ratioBasis", RatioConversion = "ratioConversion",
        WildDensity = "wildDensity", ControlledDensity = "controlledDensity", RatioSpLow = "ratioSpLow", RatioSpHigh = "ratioSpHigh",
        ReverseFlow = "reverseFlow";
    public const string AClosedAt = "aClosedAt", AOpenAt = "aOpenAt", BClosedAt = "bClosedAt", BOpenAt = "bOpenAt", SplitDeadBand = "splitDeadBand";
    public const string AAvailable = "aAvailable", BAvailable = "bAvailable", VpBranch = "vpBranch", Branches = "branches";
    public const string Selector = "selector";
    public const string LinkBias = "linkBias", LinkRateLimit = "linkRateLimit", CascadeLevels = "cascadeLevels";
    /// <summary>CHG-415: the cascade levels a structure may declare (2 = an ordinary master / slave pair).</summary>
    public const int MinCascadeLevels = 2, MaxCascadeLevels = 6;

    /// <summary>The keys of one valve of a <see cref="Branches"/> list, in the order the envelope writes them.</summary>
    public const string BranchName = "name", BranchClosedAt = "closedAt", BranchOpenAt = "openAt", BranchAvailable = "available";

    /// <summary>The known keys per kind, in the order the engine envelope writes them (the contract's order).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> KnownKeys = new Dictionary<string, string[]>
    {
        ["RATIO"] = new[]
        {
            Ratio, RatioLowWildFlow, RatioBias, RatioBasis, RatioConversion, WildDensity, ControlledDensity, RatioSpLow, RatioSpHigh, ReverseFlow,
        },
        ["SPLIT_RANGE"] = new[] { AClosedAt, AOpenAt, BClosedAt, BOpenAt, SplitDeadBand, AAvailable, BAvailable, VpBranch, Branches },
        ["OVERRIDE"] = new[] { Selector },
        ["FEEDFORWARD"] = Array.Empty<string>(),
        ["CASCADE"] = new[] { LinkBias, LinkRateLimit, CascadeLevels },
    };

    /// <summary>The split points of valves A and B: all four (or a valid <see cref="Branches"/> list) are needed before a
    /// split range can be confirmed.</summary>
    public static readonly string[] SplitPoints = { AClosedAt, AOpenAt, BClosedAt, BOpenAt };

    public static readonly string[] Selectors = { "LOW", "HIGH" };
    public static readonly string[] RatioBases = { "MASS", "VOLUME", "MOLAR" };
    public static readonly string[] ReverseFlows = { "EXCLUDE", "ALLOW" };

    /// <summary>The valve names of a split range without a <see cref="Branches"/> list.</summary>
    public static readonly string[] TwoValves = { "A", "B" };

    /// <summary>The keys whose valid value is a word stored and sent upper case.</summary>
    private static readonly string[] WordKeys = { Selector, RatioBasis, ReverseFlow, VpBranch };

    /// <summary>
    /// Checks the known keys of <paramref name="kind"/> in a settings object and adds a plain sentence per problem. Returns
    /// the settings JSON to store: the raw text as sent, except that valid words (selector, ratio basis, reverse flow, valve
    /// position branch, the valve names of a branches list) are written upper case; the raw text is kept when nothing changes.
    /// </summary>
    public static string Check(string kind, JsonElement settings, List<string> problems)
    {
        var raw = settings.GetRawText();
        if (settings.ValueKind != JsonValueKind.Object || !KnownKeys.ContainsKey(kind)) return raw;
        var valid = StructureSettingsReader.Read(kind, settings, problems);
        return Normalized(raw, settings, valid);
    }

    private static string Normalized(string raw, JsonElement settings, Dictionary<string, object> valid)
    {
        JsonObject? node = null;
        foreach (var key in WordKeys)
            if (valid.TryGetValue(key, out var w) && settings.GetProperty(key).GetString() != (string)w)
            {
                node ??= JsonNode.Parse(raw)!.AsObject();
                node[key] = (string)w;
            }
        if (valid.TryGetValue(Branches, out var list))
        {
            var branches = (List<Dictionary<string, object>>)list;
            var i = 0;
            foreach (var b in settings.GetProperty(Branches).EnumerateArray())
            {
                var want = (string)branches[i][BranchName];
                if (b.GetProperty(BranchName).GetString() != want)
                {
                    node ??= JsonNode.Parse(raw)!.AsObject();
                    node[Branches]![i]![BranchName] = want;
                }
                i++;
            }
        }
        return node?.ToJsonString() ?? raw;
    }

    /// <summary>
    /// CHG-358: the known settings of a Phase 5 structure that are present and valid, in contract order (numbers as numbers,
    /// words as upper-case strings, true / false as booleans, a branches list as a list of objects); null when there are
    /// none, or for any other kind (the key is then not sent, so those envelopes stay byte-identical). CHG-417: a CASCADE's
    /// link settings and levels are sent the same way. An invalid stored value is left out, never sent.
    /// </summary>
    public static Dictionary<string, object>? ForEnvelope(string kind, string? parametersJson)
    {
        if (!KnownKeys.TryGetValue(kind, out var keys) || keys.Length == 0) return null;
        var values = Known(kind, parametersJson);
        if (values.Count == 0) return null;
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var key in keys)
            if (values.TryGetValue(key, out var v)) result[key] = v;
        return result;
    }

    /// <summary>The valid known settings of a kind (unordered): a double per numeric key, an upper-case string per word, a
    /// bool per true / false key, and for <see cref="Branches"/> a List of Dictionary (name, closedAt, openAt[, available]).</summary>
    public static Dictionary<string, object> Known(string kind, string? parametersJson)
    {
        if (!KnownKeys.TryGetValue(kind, out var keys) || keys.Length == 0 || string.IsNullOrWhiteSpace(parametersJson))
            return new Dictionary<string, object>(StringComparer.Ordinal);
        JsonElement root;
        try { root = JsonDocument.Parse(parametersJson).RootElement; }
        catch (JsonException) { return new Dictionary<string, object>(StringComparer.Ordinal); }
        if (root.ValueKind != JsonValueKind.Object) return new Dictionary<string, object>(StringComparer.Ordinal);
        return StructureSettingsReader.Read(kind, root, null);
    }

    /// <summary>The valve names of a valid branches list in <paramref name="known"/> (upper case, list order); null without one.</summary>
    public static IReadOnlyList<string>? BranchNames(IReadOnlyDictionary<string, object> known) =>
        known.TryGetValue(Branches, out var list)
            ? ((List<Dictionary<string, object>>)list).Select(b => (string)b[BranchName]).ToList()
            : null;

    internal static string PointWord(string key) => key switch
    {
        AClosedAt => "Valve A closed point",
        AOpenAt => "Valve A open point",
        BClosedAt => "Valve B closed point",
        BOpenAt => "Valve B open point",
        _ => key,
    };

    internal static bool Has(JsonElement obj, string key, out JsonElement value) =>
        obj.TryGetProperty(key, out value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    internal static double? Num(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
}
