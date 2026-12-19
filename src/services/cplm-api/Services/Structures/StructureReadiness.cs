// CHG-357 (loop types Phase 5: ratio, split range, override, feedforward): can a structure be confirmed? Replaces Phase 1's
// "only a cascade can be confirmed". A structure is ready when the signals its engine rules need are there: as member loops,
// as structure settings, or as the extra signals the member loops declare in the Loop Registry (cpm.loop_tag_map roles
// WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON; contract loop-roles v1 "member_signals"). Pure: the store reads the declared
// roles of the member loops in one query and passes them in. A cascade is always ready (no items): unchanged.
//
// R02 B (D05 / D06): a split range may give its split as a list of valves (one position item per valve), the controller's
// own VP counts as a valve's position only when the valve position branch names that valve, and the valve position items
// are optional (they never block confirmation).
//
// Items: (key, loopId) is unique. State MET or MISSING. An item with optional = true never blocks (FF_ON: absent = on), it is
// always MET. A MET item names where the value comes from: loopId + signal = that loop's registry signal, loopId alone =
// that member loop, neither = the structure setting.
namespace Traverse.CplmApi.Services.Structures;

public sealed record ReadinessItem(string Key, string Label, string State, string? LoopId = null, string? Signal = null,
    string? Detail = null, bool? Optional = null);

public sealed record ReadinessResult(bool Ready, IReadOnlyList<ReadinessItem> Items)
{
    /// <summary>The plain sentences of the missing items, in item order.</summary>
    public string MissingText() =>
        string.Join(" ", Items.Where(i => i.State == StructureReadiness.Missing).Select(i => i.Detail ?? i.Label + " is missing."));
}

/// <summary>CHG-358: GET /structures/{id}/readiness.</summary>
public sealed record StructureReadinessView(Guid StructureId, string Kind, string Status, bool Ready, IReadOnlyList<ReadinessItem> Items)
{
    public static StructureReadinessView Of(StructureView s, ReadinessResult r) => new(s.StructureId, s.Kind, s.Status, r.Ready, r.Items);
}

/// <summary>CHG-358: POST /structures/readiness (a draft, nothing stored).</summary>
public sealed record DraftReadinessView(string Kind, bool Ready, IReadOnlyList<ReadinessItem> Items)
{
    public static DraftReadinessView Of(string kind, ReadinessResult r) => new(kind, r.Ready, r.Items);
}

public static class StructureReadiness
{
    public const string Met = "MET", Missing = "MISSING";

    /// <summary>The controller's own valve position registry role.</summary>
    private const string Vp = "VP";

    private static readonly ReadinessResult Always = new(true, Array.Empty<ReadinessItem>());

    /// <param name="kind">CASCADE, RATIO, SPLIT_RANGE, OVERRIDE or FEEDFORWARD.</param>
    /// <param name="members">The member loops and their roles (MASTER, RATIO_SLAVE, ...).</param>
    /// <param name="settingsJson">The structure's parameters object (see <see cref="StructureSettings"/>).</param>
    /// <param name="declaredRolesByLoop">Active registry signal roles per member loop (any casing).</param>
    public static ReadinessResult Evaluate(string kind, IEnumerable<(string LoopId, string Role)> members, string? settingsJson,
        IReadOnlyDictionary<string, IReadOnlySet<string>> declaredRolesByLoop)
    {
        var list = members.ToList();
        var declared = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (loop, roles) in declaredRolesByLoop)
        {
            if (!declared.TryGetValue(loop, out var set)) declared[loop] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.UnionWith(roles);
        }
        bool Declares(string? loop, string role) => loop is not null && declared.TryGetValue(loop, out var s) && s.Contains(role);
        string? One(string role) => list.FirstOrDefault(m => m.Role == role).LoopId;

        var items = kind switch
        {
            "RATIO" => Ratio(One("RATIO_SLAVE"), One("WILD_FLOW"), StructureSettings.Known(kind, settingsJson), Declares),
            "SPLIT_RANGE" => SplitRange(One(MemberRoles.Master), One("VALVE_A"), One("VALVE_B"), StructureSettings.Known(kind, settingsJson), Declares),
            "OVERRIDE" => list.Where(m => m.Role == "CANDIDATE")
                .Select(m => Declares(m.LoopId, MemberSignals.Sel)
                    ? new ReadinessItem("selected", "Selected signal", Met, m.LoopId, MemberSignals.Sel)
                    : new ReadinessItem("selected", "Selected signal", Missing, m.LoopId, MemberSignals.Sel,
                        $"Add a selected signal to {m.LoopId} in the Loop Registry."))
                .ToList(),
            "FEEDFORWARD" => Feedforward(One(MemberRoles.Slave), Declares),
            _ => null,
        };
        if (items is null) return Always;
        return new ReadinessResult(items.All(i => i.State == Met), items);
    }

    private static List<ReadinessItem> Ratio(string? slave, string? wildLoop, Dictionary<string, object> settings, Func<string?, string, bool> declares)
    {
        var items = new List<ReadinessItem>();
        // the wild flow: a WILD_FLOW member loop (its PV is used), else the ratio slave's own wild flow signal
        if (wildLoop is not null) items.Add(new("wildFlow", "Wild flow", Met, wildLoop));
        else if (declares(slave, MemberSignals.WildFlow)) items.Add(new("wildFlow", "Wild flow", Met, slave, MemberSignals.WildFlow));
        else items.Add(new("wildFlow", "Wild flow", Missing, slave, MemberSignals.WildFlow,
            slave is null ? "Add the wild flow loop." : $"Add the wild flow loop, or a wild flow signal to {slave} in the Loop Registry."));
        // the ratio: the live ratio set point signal when the slave has one, else the ratio setting
        if (declares(slave, MemberSignals.RatioSp)) items.Add(new("ratio", "Ratio", Met, slave, MemberSignals.RatioSp));
        else if (settings.ContainsKey(StructureSettings.Ratio)) items.Add(new("ratio", "Ratio", Met));
        else items.Add(new("ratio", "Ratio", Missing, slave, MemberSignals.RatioSp,
            slave is null ? "Enter the ratio." : $"Enter the ratio, or add a ratio set point signal to {slave} in the Loop Registry."));
        return items;
    }

    private static List<ReadinessItem> SplitRange(string? controller, string? valveA, string? valveB, Dictionary<string, object> settings,
        Func<string?, string, bool> declares)
    {
        var items = new List<ReadinessItem>
        {
            controller is null
                ? new("controller", "Split-range controller", Missing, Detail: "Add the split-range controller.")
                : new("controller", "Split-range controller", Met, controller),
        };
        // R02 B: the split is given either as the four valve A / B points or as a list of valves
        var names = StructureSettings.BranchNames(settings);
        var absent = StructureSettings.SplitPoints.Where(k => !settings.ContainsKey(k)).ToList();
        items.Add(names is not null || absent.Count == 0
            ? new("splitPoints", "Split points", Met)
            : new("splitPoints", "Split points", Missing,
                Detail: $"Enter the split points: {string.Join(", ", absent.Select(k => "v" + StructureSettings.PointWord(k)[1..]))}."));
        // R02 D05 / D06: a valve's position is optional context, it never blocks confirmation. Without it that valve's
        // position checks are unavailable and the rest of the split is still judged; a confirmed split stops the engine
        // comparing a valve position with the unmapped controller output.
        var vpBranch = settings.TryGetValue(StructureSettings.VpBranch, out var vb) ? (string)vb : null;
        var valves = names ?? StructureSettings.TwoValves;
        for (var i = 0; i < valves.Count; i++)
        {
            var name = valves[i];
            var member = name == "A" ? valveA : name == "B" ? valveB : null;
            items.Add(Valve(name, i == 0, controller, member, vpBranch, declares));
        }
        return items;
    }

    /// <summary>One valve's position, always MET and optional. Its source, in order: the controller's own VP only when the
    /// valve position branch names this valve; the controller's VP_B for valve B; the VALVE_A / VALVE_B member loop.</summary>
    private static ReadinessItem Valve(string name, bool first, string? controller, string? valveLoop, string? vpBranch,
        Func<string?, string, bool> declares)
    {
        string key = "valve" + name, label = $"Valve {name} position";
        if (vpBranch == name && declares(controller, Vp)) return new(key, label, Met, controller, Vp, Optional: true);
        if (name == "B" && declares(controller, MemberSignals.VpB)) return new(key, label, Met, controller, MemberSignals.VpB, Optional: true);
        if (valveLoop is not null) return new(key, label, Met, valveLoop, Optional: true);
        var signal = controller is null ? null : name switch { "A" => Vp, "B" => MemberSignals.VpB, _ => null };
        if (first && vpBranch is null && declares(controller, Vp))
            return new(key, label, Met, controller, Vp,
                $"Optional: {controller}'s own valve position is used once you say which valve it measures (valve position branch).", true);
        var add = name is not ("A" or "B") ? ""
            : controller is null ? $" Add the valve {name} loop."
            : $" Add the valve {name} loop, or a valve {name} position signal to {controller} in the Loop Registry.";
        return new(key, label, Met, controller, signal, $"Optional: without it valve {name}'s position checks are not available.{add}", true);
    }

    private static List<ReadinessItem> Feedforward(string? controlled, Func<string?, string, bool> declares)
    {
        if (controlled is null)
            return new List<ReadinessItem> { new("ffSignal", "Feedforward signal", Missing, Detail: "Add the controlled loop.") };
        return new List<ReadinessItem>
        {
            declares(controlled, MemberSignals.Ff)
                ? new("ffSignal", "Feedforward signal", Met, controlled, MemberSignals.Ff)
                : new("ffSignal", "Feedforward signal", Missing, controlled, MemberSignals.Ff,
                    $"Add a feedforward signal to {controlled} in the Loop Registry."),
            // optional: never blocks; without it the feedforward counts as on
            declares(controlled, MemberSignals.FfOn)
                ? new("ffOn", "Feedforward on / off", Met, controlled, MemberSignals.FfOn, Optional: true)
                : new("ffOn", "Feedforward on / off", Met, controlled, MemberSignals.FfOn,
                    "Optional: without it the feedforward counts as on.", Optional: true),
        };
    }
}
