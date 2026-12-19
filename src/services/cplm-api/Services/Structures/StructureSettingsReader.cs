// CHG-357 / R02 B (loop types Phase 5 structure settings): reads the known keys of a kind from a settings object. One reader
// serves both callers: the save check (problems != null: one plain sentence per problem) and the valid values the readiness
// check and the engine envelope use (problems == null). A value that is invalid is never returned; where two keys only make
// sense together (both densities, the ratio set point limits, a valve's closed and open points) a broken pair is left out
// whole, and a branches list with any problem is left out whole (never a partial list).
using System.Text.Json;
using static Traverse.CplmApi.Services.Structures.StructureSettings;

namespace Traverse.CplmApi.Services.Structures;

internal static class StructureSettingsReader
{
    public const int MinBranches = 2, MaxBranches = 8, MaxNameLength = 8;
    private const string PointRange = "must be a number from 0 to 100 (% of the controller output).";

    /// <summary>The valid known settings of <paramref name="kind"/> in <paramref name="obj"/> (an object); problems are added
    /// to <paramref name="problems"/> when it is given.</summary>
    public static Dictionary<string, object> Read(string kind, JsonElement obj, List<string>? problems)
    {
        var p = problems ?? new List<string>();
        var v = new Dictionary<string, object>(StringComparer.Ordinal);
        switch (kind)
        {
            case "RATIO": ReadRatio(obj, v, p); break;
            case "SPLIT_RANGE": ReadSplitRange(obj, v, p); break;
            case "OVERRIDE": Word(obj, Selector, Selectors, "The selector must be LOW or HIGH.", v, p); break;
            case "CASCADE": ReadCascade(obj, v, p); break;
        }
        return v;
    }

    private static void ReadRatio(JsonElement obj, Dictionary<string, object> v, List<string> p)
    {
        Number(obj, Ratio, n => n > 0, "The ratio must be a number above 0.", v, p);
        Number(obj, RatioLowWildFlow, n => n >= 0, "The very low wild flow limit must be a number, 0 or more.", v, p);
        Number(obj, RatioBias, _ => true, "The ratio bias must be a number.", v, p);
        Word(obj, RatioBasis, RatioBases, "The ratio basis must be MASS, VOLUME or MOLAR.", v, p);
        Number(obj, RatioConversion, n => n > 0, "The ratio conversion must be a number above 0.", v, p);
        Number(obj, WildDensity, n => n > 0, "The wild flow density must be a number above 0.", v, p);
        Number(obj, ControlledDensity, n => n > 0, "The controlled flow density must be a number above 0.", v, p);
        // the densities only mean something together: one valid and the other not given is a problem; neither is sent alone
        bool wild = v.ContainsKey(WildDensity), controlled = v.ContainsKey(ControlledDensity);
        if (wild != controlled)
        {
            if (!Has(obj, wild ? ControlledDensity : WildDensity, out _)) p.Add("Enter both densities, or neither.");
            v.Remove(WildDensity);
            v.Remove(ControlledDensity);
        }
        Number(obj, RatioSpLow, _ => true, "The ratio set point low limit must be a number.", v, p);
        Number(obj, RatioSpHigh, _ => true, "The ratio set point high limit must be a number.", v, p);
        if (v.TryGetValue(RatioSpLow, out var low) && v.TryGetValue(RatioSpHigh, out var high) && (double)low >= (double)high)
        {
            p.Add("The ratio set point low limit must be below the high limit.");
            v.Remove(RatioSpLow);
            v.Remove(RatioSpHigh);
        }
        Word(obj, ReverseFlow, ReverseFlows, "Reverse flow must be EXCLUDE or ALLOW.", v, p);
    }

    /// <summary>CHG-417 (R02 L2): the declared link transforms the engine applies to the expected slave SP; CHG-415 (R02 18):
    /// the number of cascade levels (above 2 = multi-stage: the pair checks are not supported).</summary>
    private static void ReadCascade(JsonElement obj, Dictionary<string, object> v, List<string> p)
    {
        Number(obj, LinkBias, _ => true, "The link bias must be a number.", v, p);
        Number(obj, LinkRateLimit, n => n > 0, "The link rate limit must be a number above 0.", v, p);
        Number(obj, CascadeLevels, n => n == Math.Floor(n) && n is >= MinCascadeLevels and <= MaxCascadeLevels,
            $"The cascade levels must be a whole number from {MinCascadeLevels} to {MaxCascadeLevels}.", v, p);
    }

    private static void ReadSplitRange(JsonElement obj, Dictionary<string, object> v, List<string> p)
    {
        foreach (var key in SplitPoints)
            Number(obj, key, n => n is >= 0 and <= 100, $"{PointWord(key)} {PointRange}", v, p);
        // a valve whose closed and open points are equal has no usable split: neither point is sent
        foreach (var (closed, open, valve) in new[] { (AClosedAt, AOpenAt, "A"), (BClosedAt, BOpenAt, "B") })
            if (v.TryGetValue(closed, out var c) && v.TryGetValue(open, out var o) && (double)c == (double)o)
            {
                p.Add($"Valve {valve} cannot be closed and fully open at the same output.");
                v.Remove(closed);
                v.Remove(open);
            }
        Number(obj, SplitDeadBand, n => n is >= 0 and <= 10, "The split dead band must be a number from 0 to 10.", v, p);
        Bool(obj, AAvailable, "Valve A available must be true or false.", v, p);
        Bool(obj, BAvailable, "Valve B available must be true or false.", v, p);

        IReadOnlyList<string>? valves = TwoValves;
        if (Has(obj, Branches, out var list))
        {
            var branches = ReadBranches(list, p);
            valves = branches?.Select(b => (string)b[BranchName]).ToList();
            if (branches is not null) v[Branches] = branches;
            if (SplitPoints.Any(k => Has(obj, k, out _)))
            {
                // two ways to say the same thing: neither is used
                p.Add("Enter the split as valve A and B points or as a list of valves, not both.");
                v.Remove(Branches);
                foreach (var k in SplitPoints) v.Remove(k);
                valves = null;
            }
        }
        if (Has(obj, VpBranch, out var vb))
        {
            var text = vb.ValueKind == JsonValueKind.String ? vb.GetString()!.Trim() : null;
            var word = text is not null && IsName(text) ? text.ToUpperInvariant() : null;   // checked before upper-casing
            if (word is not null && valves is not null && valves.Contains(word)) v[VpBranch] = word;
            else if (valves is not null) p.Add($"The valve position branch must be one of the valves: {string.Join(", ", valves)}.");
            // no usable list of valves (its own problems are listed): only a malformed name is a further problem
            else if (word is null) p.Add("The valve position branch must name one of the valves.");
        }
    }

    /// <summary>The valves of a branches list, each {name (upper case), closedAt, openAt[, available]}; null when the list
    /// or any valve in it has a problem (each problem is added).</summary>
    private static List<Dictionary<string, object>>? ReadBranches(JsonElement list, List<string> p)
    {
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is < MinBranches or > MaxBranches)
        {
            p.Add($"The list of valves must have {MinBranches} to {MaxBranches} valves.");
            return null;
        }
        var result = new List<Dictionary<string, object>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ok = true;
        var i = 0;
        foreach (var b in list.EnumerateArray())
        {
            i++;
            if (b.ValueKind != JsonValueKind.Object)
            {
                p.Add($"Valve {i} in the list must have a name, a closed point and an open point.");
                ok = false;
                continue;
            }
            var before = p.Count;
            var text = Has(b, BranchName, out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()!.Trim() : null;
            var name = text is not null && IsName(text) ? text.ToUpperInvariant() : null;   // checked before upper-casing
            string label;
            if (name is null)
            {
                p.Add($"Valve {i} in the list needs a name of 1 to {MaxNameLength} letters, digits or _.");
                label = $"Valve {i} in the list:";
            }
            else
            {
                label = $"Valve {name}";
                if (!seen.Add(name)) p.Add($"The valve name {name} is used more than once.");
            }
            var closed = Has(b, BranchClosedAt, out var c) && Num(c) is { } cn and >= 0 and <= 100 ? cn : (double?)null;
            var open = Has(b, BranchOpenAt, out var o) && Num(o) is { } on and >= 0 and <= 100 ? on : (double?)null;
            if (closed is null) p.Add($"{label} closed point {PointRange}");
            if (open is null) p.Add($"{label} open point {PointRange}");
            if (closed is not null && closed == open) p.Add($"{label} cannot be closed and fully open at the same output.");
            bool? available = null;
            if (Has(b, BranchAvailable, out var a))
            {
                if (a.ValueKind is JsonValueKind.True or JsonValueKind.False) available = a.GetBoolean();
                else p.Add($"{label} available must be true or false.");
            }
            if (p.Count > before) { ok = false; continue; }
            var valve = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [BranchName] = name!, [BranchClosedAt] = closed!.Value, [BranchOpenAt] = open!.Value,
            };
            if (available is { } av) valve[BranchAvailable] = av;
            result.Add(valve);
        }
        return ok ? result : null;
    }

    /// <summary>1 to 8 of A-Z, a-z, 0-9 and _.</summary>
    private static bool IsName(string s) =>
        s.Length is >= 1 and <= MaxNameLength && s.All(ch => ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    private static void Number(JsonElement obj, string key, Func<double, bool> ok, string problem, Dictionary<string, object> v, List<string> p)
    {
        if (!Has(obj, key, out var e)) return;
        if (Num(e) is { } n && ok(n)) v[key] = n;
        else p.Add(problem);
    }

    private static void Word(JsonElement obj, string key, string[] words, string problem, Dictionary<string, object> v, List<string> p)
    {
        if (!Has(obj, key, out var e)) return;
        var word = e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim().ToUpperInvariant() : null;
        if (word is not null && words.Contains(word)) v[key] = word;
        else p.Add(problem);
    }

    private static void Bool(JsonElement obj, string key, string problem, Dictionary<string, object> v, List<string> p)
    {
        if (!Has(obj, key, out var e)) return;
        if (e.ValueKind is JsonValueKind.True or JsonValueKind.False) v[key] = e.GetBoolean();
        else p.Add(problem);
    }
}
