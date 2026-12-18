namespace Traverse.CplmApi.Services.Instruments;

/// <summary>An active loop as coverage needs it: whether a valve device is expected (the VP applicability rule).</summary>
public sealed record CoverageLoop(string LoopId, string? DisplayName, string? Unit, bool ValveExpected);

public sealed record LoopGap(string LoopId, string? DisplayName, string? Unit, IReadOnlyList<string> Missing);

public sealed record SilentDevice(string TagKey, string TagName, string? DeviceTypeCode, string? AreaId, string? UnitId,
    bool Linked, string? ImportedState);

public sealed record UnknownTag(string TagKey, string? TagName, string? DeviceType, string? State, bool NoComm,
    DateTime? FirstSeenAt, DateTime? LastReceivedAt, int Messages);

public sealed record CoverageReport(
    int Loops, int Devices, IReadOnlyList<LoopGap> LoopsWithoutDevice, IReadOnlyList<SilentDevice> DevicesNeverReported,
    IReadOnlyList<UnknownTag> UnknownTags);

/// <summary>
/// CHG-285 (H1.6): the instrument engineer's to-do list. Loops without a device: an active loop with no open PRIMARY link on
/// PV ("PV"), or - when it has a valve (VP applicability EXPECTED) - no open VALVE_POSITIONER link on VP or OP ("VALVE").
/// Devices never reported: in the list, not decommissioned, and no PRM message ever (a state from the import does not count);
/// linked devices first, they matter most. Unknown tags: PRM sends them but the list does not have them.
/// </summary>
public static class InstrumentCoverage
{
    public const string MissingPv = "PV";
    public const string MissingValve = "VALVE";

    public static CoverageReport Build(IReadOnlyList<CoverageLoop> loops, IReadOnlyList<InstrumentRecord> catalogue,
        IReadOnlyList<InstrumentLinkView> openLinks, IReadOnlyDictionary<string, DeviceState> states)
    {
        var byLoop = openLinks.GroupBy(l => l.LoopId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var gaps = new List<LoopGap>();
        foreach (var loop in loops)
        {
            byLoop.TryGetValue(loop.LoopId, out var links);
            links ??= new List<InstrumentLinkView>();
            var missing = new List<string>();
            if (!links.Any(l => l.SignalRole == "PV" && l.LinkKind == LinkKinds.Primary)) missing.Add(MissingPv);
            if (loop.ValveExpected && !links.Any(l => l.LinkKind == LinkKinds.ValvePositioner)) missing.Add(MissingValve);
            if (missing.Count > 0) gaps.Add(new LoopGap(loop.LoopId, loop.DisplayName, loop.Unit, missing));
        }
        var linkedKeys = openLinks.Select(l => l.TagKey).ToHashSet(StringComparer.Ordinal);
        var silent = catalogue
            .Where(d => !d.IsDecommissioned && !(states.TryGetValue(d.TagKey, out var s) && s.FirstSeenAt is not null))
            .Select(d => new SilentDevice(d.TagKey, d.TagName, d.DeviceTypeCode, d.AreaId, d.UnitId, linkedKeys.Contains(d.TagKey),
                states.TryGetValue(d.TagKey, out var s) && s.StateSource == PrmStateRule.SourceImport ? s.State : null))
            .OrderBy(d => d.Linked ? 0 : 1).ThenBy(d => d.TagKey, StringComparer.Ordinal)
            .ToList();
        var known = catalogue.Select(d => d.TagKey).ToHashSet(StringComparer.Ordinal);
        var unknown = states.Where(kv => kv.Value.FirstSeenAt is not null && !known.Contains(kv.Key))
            .Select(kv => new UnknownTag(kv.Key, kv.Value.PrmTagName, kv.Value.PrmDeviceType, kv.Value.State, kv.Value.NoComm,
                kv.Value.FirstSeenAt, kv.Value.LastReceivedAt, kv.Value.MessageCount))
            .OrderBy(u => u.TagKey, StringComparer.Ordinal)
            .ToList();
        return new CoverageReport(loops.Count, catalogue.Count, gaps.OrderBy(g => g.LoopId, StringComparer.OrdinalIgnoreCase).ToList(),
            silent, unknown);
    }
}
