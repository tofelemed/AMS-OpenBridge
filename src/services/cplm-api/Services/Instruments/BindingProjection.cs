using System.Text.Json;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>One loop signal → device link as the projection reads it (cpm.instrument_link).</summary>
public sealed record ProjectionLink(Guid LinkId, string LoopId, string SignalRole, string TagKey, string Kind, DateTime ValidFrom, DateTime? ValidTo);

/// <summary>A CASCADE structure the loop belongs to (confirmed, or retired after it was confirmed), with the other members.</summary>
public sealed record ProjectionCascade(Guid StructureId, DateTime ValidFrom, DateTime? ValidTo, IReadOnlyList<string> PartnerLoopIds);

/// <summary>One entry of the binding list (snake_case on the wire; see <see cref="BindingProjection.ValueJson"/>).</summary>
public sealed record ProjectionBinding(
    string BindingId, string SignalRole, string Kind, string DeviceId, DateTime ValidFrom, DateTime? ValidTo, string? PartnerLoopId);

/// <summary>
/// CHG-305 (loop types H2, owner decision O-6): the value of the metadata attribute cplm.loop.binding, built from the instrument
/// links instead of cpm.signal_device_binding_history. Pure: the publisher reads the rows, this decides the list.
/// <list type="bullet">
/// <item>Every link of the loop, open and ended (the engine needs the history), with its kind.</item>
/// <item>Structure dependencies: for each CASCADE the loop is in, each partner's PRIMARY link on PV becomes PARTNER_PV, and its
///   VALVE_POSITIONER link (on VP or OP; when it has none, a PRIMARY link on VP) becomes PARTNER_VP, kind DEPENDENCY, valid for
///   the overlap of the partner link and the structure only. binding_id = "&lt;partner link id&gt;@&lt;this loop&gt;".</item>
/// <item>health_mode (the loop's effective mode now) and health_mode_history (its effective timeline).</item>
/// </list>
/// </summary>
public static class BindingProjection
{
    public const string Attribute = "cplm.loop.binding";
    public const int Version = 2;
    public const string Source = "instrument_link";
    public const string SourceId = "prm";
    public const string PartnerPv = "PARTNER_PV";
    public const string PartnerVp = "PARTNER_VP";

    /// <summary>The binding list: own links, then the partner dependencies; ordered by signal_role, kind, valid_from.</summary>
    public static IReadOnlyList<ProjectionBinding> Bindings(string loopId, IEnumerable<ProjectionLink> links,
        IEnumerable<ProjectionCascade> cascades, IReadOnlyDictionary<string, IReadOnlyList<ProjectionLink>> partnerLinks)
    {
        var list = links
            .Where(l => string.Equals(l.LoopId, loopId, StringComparison.OrdinalIgnoreCase))
            .Select(l => new ProjectionBinding(l.LinkId.ToString(), l.SignalRole, l.Kind, l.TagKey, Utc(l.ValidFrom), Opt(l.ValidTo), null))
            .ToList();
        var used = new HashSet<string>(list.Select(b => b.BindingId), StringComparer.Ordinal);
        foreach (var s in cascades.OrderBy(c => c.ValidFrom).ThenBy(c => c.StructureId))
        foreach (var partner in s.PartnerLoopIds.Where(p => !string.Equals(p, loopId, StringComparison.OrdinalIgnoreCase))
                     .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.Ordinal))
        {
            var pl = Lookup(partnerLinks, partner);
            var positioners = pl.Where(l => l.Kind == LinkKinds.ValvePositioner && l.SignalRole is "VP" or "OP").ToList();
            if (positioners.Count == 0) positioners = pl.Where(l => l.Kind == LinkKinds.Primary && l.SignalRole == "VP").ToList();
            var sources = pl.Where(l => l.Kind == LinkKinds.Primary && l.SignalRole == "PV").Select(l => (PartnerPv, l))
                .Concat(positioners.Select(l => (PartnerVp, l)));
            foreach (var (role, l) in sources)
            {
                var from = Max(Utc(l.ValidFrom), Utc(s.ValidFrom));
                var to = Min(Opt(l.ValidTo), Opt(s.ValidTo));
                if (to is not null && to <= from) continue;   // the link and the structure never overlapped
                var id = $"{l.LinkId}@{loopId}";
                for (var n = 2; !used.Add(id); n++) id = $"{l.LinkId}@{loopId}#{n}";   // same partner link in two structures
                list.Add(new ProjectionBinding(id, role, LinkKinds.Dependency, l.TagKey, from, to, partner));
            }
        }
        return list.OrderBy(b => b.SignalRole, StringComparer.Ordinal).ThenBy(b => b.Kind, StringComparer.Ordinal)
            .ThenBy(b => b.ValidFrom).ThenBy(b => b.BindingId, StringComparer.Ordinal).ToList();
    }

    /// <summary>The attribute value (a JSON string; snake_case names the engine parses).</summary>
    public static string ValueJson(string loopId, string? unit, string healthMode, IReadOnlyList<HealthModeStep> modeHistory,
        IReadOnlyList<ProjectionBinding> bindings) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["loop_id"] = loopId,
            ["version"] = Version,
            ["source"] = Source,
            ["unit"] = string.IsNullOrWhiteSpace(unit) ? null : unit,
            ["health_mode"] = HealthModeRules.IsMode(healthMode) ? healthMode : HealthModeRules.Watch,
            ["health_mode_history"] = modeHistory.Select(s => new Dictionary<string, object> { ["mode"] = s.Mode, ["from_ms"] = s.FromMs }).ToList(),
            ["bindings"] = bindings.Select(b => new Dictionary<string, object?>
            {
                ["binding_id"] = b.BindingId,
                ["signal_role"] = b.SignalRole,
                ["kind"] = b.Kind,
                ["device_id"] = b.DeviceId,
                ["installation_id"] = null,
                ["source_id"] = SourceId,
                ["valid_from_ms"] = HealthModeRules.Ms(b.ValidFrom),
                ["valid_to_ms"] = b.ValidTo is { } t ? HealthModeRules.Ms(t) : null,
                ["partner_loop_id"] = b.PartnerLoopId,
                ["variable_id"] = null,
            }).ToList(),
        });

    /// <summary>The metadata envelope, the same shape the old publisher sent (and cplm.loop.evidence uses).</summary>
    public static string Envelope(string loopId, string value) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["calcInstanceId"] = loopId,
            ["parameters"] = new[] { new Dictionary<string, string> { ["name"] = Attribute, ["value"] = value } },
        });

    /// <summary>The Kafka key: its own key per loop, so compaction keeps it beside the loop's evidence envelope.</summary>
    public static string Key(string loopId) => loopId + "|binding";

    private static IReadOnlyList<ProjectionLink> Lookup(IReadOnlyDictionary<string, IReadOnlyList<ProjectionLink>> map, string loop)
    {
        if (map.TryGetValue(loop, out var l)) return l;
        foreach (var (k, v) in map) if (string.Equals(k, loop, StringComparison.OrdinalIgnoreCase)) return v;
        return Array.Empty<ProjectionLink>();
    }

    private static DateTime Utc(DateTime t) => HealthModeRules.Utc(t);
    private static DateTime? Opt(DateTime? t) => t is { } v ? Utc(v) : null;
    private static DateTime Max(DateTime a, DateTime b) => a >= b ? a : b;
    private static DateTime? Min(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a <= b ? a : b;
}
