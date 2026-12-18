using System.Text.RegularExpressions;

namespace Traverse.CplmApi.Services.Instruments;

public enum DeviceClass { Unknown, Positioner, Flow, Pressure, Temperature, Level }

/// <summary>A suggested device for a loop signal; the user confirms it (nothing is linked by spelling alone).</summary>
public sealed record InstrumentSuggestion(
    string SignalRole, string Kind, string TagKey, string TagName, string? DeviceTypeCode, string? UnitId, string Reason, bool TwinValve);

/// <summary>
/// CHG-283 (H1.4): suggestions per loop from the tag number and the device type, and the dropdown's device options. Plan 4.2:
/// tag spelling is not uniform (FT-10302, LT_40101, TV10102-A, an FF suffix on Fieldbus devices, A / B on twin valves), so
/// tags are compared on letters + number after dropping separators and the FF suffix. FIC10409 suggests FT10409 (or FIT10409)
/// for PV and FV10409 (or FCV10409) for the valve; twin valves A / B are both offered and marked (a split-range hint).
/// Decommissioned devices are never offered. Device type words decide what fits; an unknown type fits anything.
/// </summary>
public static class InstrumentSuggestions
{
    private static readonly Regex TagShape = new("^(?<letters>[A-Z]+)(?<num>[0-9]+)(?<suffix>[A-Z]*)$", RegexOptions.Compiled);

    public sealed record TagParts(string Letters, string Number, string Suffix);

    /// <summary>Letters, number and suffix of a tag; separators and a trailing FF (Fieldbus) are dropped. Null: not that shape.</summary>
    public static TagParts? Parse(string? tag)
    {
        var s = new string((tag ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        var m = TagShape.Match(s);
        if (!m.Success) return null;
        var suffix = m.Groups["suffix"].Value;
        if (suffix.EndsWith("FF", StringComparison.Ordinal)) suffix = suffix[..^2];
        return new TagParts(m.Groups["letters"].Value, m.Groups["num"].Value.TrimStart('0').PadLeft(1, '0'), suffix);
    }

    /// <summary>The measured-variable letters of a loop tag: FIC → F, PDIC → PD, TC → T.</summary>
    public static string Variable(string loopLetters)
    {
        var v = loopLetters;
        if (v.Length > 1 && v.EndsWith('C')) v = v[..^1];
        if (v.Length > 1 && v.EndsWith('I')) v = v[..^1];
        return v;
    }

    public static DeviceClass Classify(string? deviceTypeCode)
    {
        var t = (deviceTypeCode ?? "").ToUpperInvariant();
        if (t.Contains("POSITIONER") || t.Contains("VALVE")) return DeviceClass.Positioner;
        if (t.Contains("FLOW")) return DeviceClass.Flow;
        if (t.Contains("PRESS")) return DeviceClass.Pressure;
        if (t.Contains("TEMP")) return DeviceClass.Temperature;
        if (t.Contains("LEVEL")) return DeviceClass.Level;
        return DeviceClass.Unknown;
    }

    private static DeviceClass ForVariable(string variable) => variable.Length == 0 ? DeviceClass.Unknown : variable[0] switch
    {
        'F' => DeviceClass.Flow,
        'P' => DeviceClass.Pressure,
        'T' => DeviceClass.Temperature,
        'L' => DeviceClass.Level,
        _ => DeviceClass.Unknown,
    };

    /// <summary>Whether a device can serve this signal and kind: a positioner only as a valve device, a transmitter elsewhere.</summary>
    public static bool Fits(InstrumentRecord d, string role, string kind)
    {
        var c = Classify(d.DeviceTypeCode);
        if (c == DeviceClass.Unknown) return true;
        if (kind == LinkKinds.ValvePositioner || role == "VP") return c == DeviceClass.Positioner;
        return c != DeviceClass.Positioner || kind == LinkKinds.Dependency;
    }

    /// <summary>Suggestions for one loop; devices already linked to that signal are left out.</summary>
    public static IReadOnlyList<InstrumentSuggestion> ForLoop(string loopId, IEnumerable<InstrumentRecord> catalogue,
        IEnumerable<InstrumentLinkView> openLinks)
    {
        var loop = Parse(loopId);
        if (loop is null) return Array.Empty<InstrumentSuggestion>();
        var variable = Variable(loop.Letters);
        var linked = openLinks.Select(l => (l.SignalRole, l.TagKey)).ToHashSet();
        var sameNumber = catalogue.Where(d => !d.IsDecommissioned)
            .Select(d => (Device: d, Parts: Parse(d.TagName)))
            .Where(x => x.Parts is not null && x.Parts.Number == loop.Number)
            .ToList();
        var result = new List<InstrumentSuggestion>();
        foreach (var (d, p) in sameNumber)
        {
            var c = Classify(d.DeviceTypeCode);
            if ((p!.Letters == variable + "T" || p.Letters == variable + "IT")
                && c is not DeviceClass.Positioner && (c == DeviceClass.Unknown || ForVariable(variable) is DeviceClass.Unknown || c == ForVariable(variable))
                && !linked.Contains(("PV", d.TagKey)))
                result.Add(new InstrumentSuggestion("PV", LinkKinds.Primary, d.TagKey, d.TagName, d.DeviceTypeCode, d.UnitId,
                    $"Same number as {loopId}, a {variable} transmitter", false));
        }
        var valves = sameNumber.Where(x => (x.Parts!.Letters == variable + "V" || x.Parts.Letters == variable + "CV")
                                           && Classify(x.Device.DeviceTypeCode) is DeviceClass.Positioner or DeviceClass.Unknown
                                           && !linked.Contains(("VP", x.Device.TagKey)))
            .ToList();
        var twin = valves.Count > 1 && valves.Any(v => v.Parts!.Suffix == "A") && valves.Any(v => v.Parts!.Suffix == "B");
        foreach (var (d, p) in valves)
            result.Add(new InstrumentSuggestion("VP", LinkKinds.ValvePositioner, d.TagKey, d.TagName, d.DeviceTypeCode, d.UnitId,
                twin && p!.Suffix is "A" or "B"
                    ? $"Same number as {loopId}; valve {p!.Suffix} of a twin pair (maybe a split-range loop)"
                    : $"Same number as {loopId}, its valve", twin && p!.Suffix is "A" or "B"));
        return result.OrderBy(s => s.SignalRole == "PV" ? 0 : 1).ThenBy(s => s.TagKey, StringComparer.Ordinal).ToList();
    }

    /// <summary>The dropdown: devices that fit the signal and are not decommissioned, matching the search text, suggested first.</summary>
    public static IReadOnlyList<InstrumentRecord> Options(IEnumerable<InstrumentRecord> catalogue, string role, string kind,
        string? search, IReadOnlyCollection<string> suggestedKeys, int limit)
    {
        var q = TagKey.Normalize(search);
        return catalogue.Where(d => !d.IsDecommissioned && Fits(d, role, kind)
                                    && (q.Length == 0 || d.TagKey.Contains(q, StringComparison.Ordinal)))
            .OrderBy(d => suggestedKeys.Contains(d.TagKey) ? 0 : 1)
            .ThenBy(d => d.TagKey, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 200))
            .ToList();
    }
}
