// Loop types Phase 1 (design section 2): the structure rules as pure functions, so every rule is unit-tested without a
// database. The store applies them inside one serialised transaction (ControlStructureStore).
using System.Text.Json;
using Traverse.CplmApi.Services.Config;

namespace Traverse.CplmApi.Services.Structures;

public static class ControlStructureRules
{
    public const int MaxNameLength = 128;
    public const int MaxNoteLength = 500;
    public const int MaxParametersLength = 4000;
    public const int MaxMembers = 16;
    /// <summary>Clock tolerance between the browser and the server for "starts now".</summary>
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(2);

    /// <summary>The member keys a structure may carry (scale low / high, bias, split low / high), all numbers.</summary>
    public static readonly string[] MemberParameterKeys = { "scaleLow", "scaleHigh", "bias", "splitLow", "splitHigh" };

    /// <summary>Roles per kind: (role, min, max). Every member's role must be listed for its kind. CHG-357 (loop types Phase 5):
    /// relaxed so plant structures can be described - a ratio's wild flow may be a signal of the ratio slave, a split range
    /// may be its controller alone (valve positions as its signals), a feedforward's input may be a signal of the controlled
    /// loop (SLAVE). A split range still needs its controller or both valve loops (SplitRangeProblem).</summary>
    private static readonly Dictionary<string, (string Role, int Min, int Max)[]> Shapes = new()
    {
        ["CASCADE"] = new[] { (MemberRoles.Master, 1, 1), (MemberRoles.Slave, 1, 1) },
        ["RATIO"] = new[] { ("RATIO_SLAVE", 1, 1), ("WILD_FLOW", 0, MaxMembers) },
        ["SPLIT_RANGE"] = new[] { (MemberRoles.Master, 0, 1), ("VALVE_A", 0, 1), ("VALVE_B", 0, 1) },
        ["OVERRIDE"] = new[] { ("CANDIDATE", 2, MaxMembers) },
        ["FEEDFORWARD"] = new[] { (MemberRoles.Slave, 1, 1), ("FF_INPUT", 0, MaxMembers) },
    };

    /// <summary>CHG-357: a split range needs its controller (the master), or both valve loops.</summary>
    internal static string? SplitRangeProblem(IReadOnlyList<StructureMember> members)
    {
        if (members.Any(m => m.Role == MemberRoles.Master)) return null;
        return members.Any(m => m.Role == "VALVE_A") && members.Any(m => m.Role == "VALVE_B")
            ? null
            : "A split range needs its controller, or both valve loops.";
    }

    public static string KindWord(string kind) => kind switch
    {
        "CASCADE" => "cascade",
        "RATIO" => "ratio",
        "SPLIT_RANGE" => "split range",
        "OVERRIDE" => "override",
        "FEEDFORWARD" => "feedforward",
        _ => kind.ToLowerInvariant(),
    };

    private static string RoleWord(string role) => role.Replace('_', ' ').ToLowerInvariant();

    /// <summary>"a ratio" / "an override" (CHG-286, lab: "A override" read wrong); capital for a sentence start.</summary>
    internal static string Article(string word, bool capital = false)
    {
        var an = word.Length > 0 && "aeiou".Contains(char.ToLowerInvariant(word[0]));
        return (capital ? (an ? "An " : "A ") : (an ? "an " : "a ")) + word;
    }

    /// <summary>Checks a create / edit request and returns it normalised (upper-case codes, defaults filled). Every problem is
    /// listed in one plain message.</summary>
    public static ValidStructure Validate(StructureRequest? req, DateTime nowUtc)
    {
        if (req is null) throw new StructureValidationException("Nothing was sent.");
        var problems = new List<string>();
        var kind = (req.Kind ?? "").Trim().ToUpperInvariant();
        if (!StructureKinds.All.Contains(kind))
            problems.Add($"Choose a type: {string.Join(", ", StructureKinds.All.Select(KindWord))}.");

        var members = new List<StructureMember>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in req.Members ?? Array.Empty<StructureMemberRequest>())
        {
            var loopId = (m?.LoopId ?? "").Trim();
            var role = (m?.Role ?? "").Trim().ToUpperInvariant();
            var drives = string.IsNullOrWhiteSpace(m?.OutputDrives) ? null : m!.OutputDrives!.Trim().ToUpperInvariant();
            if (loopId.Length == 0) { problems.Add("Every member needs a loop."); continue; }
            if (loopId.Length > 64) { problems.Add($"Loop '{loopId[..20]}...' is not a loop id."); continue; }
            if (!seen.Add(loopId)) { problems.Add($"{loopId} is listed twice. A loop has one role in a structure."); continue; }
            if (!MemberRoles.All.Contains(role)) { problems.Add($"{loopId}: choose a role."); continue; }
            if (drives is not null && !OutputDrives.All.Contains(drives))
            { problems.Add($"{loopId}: the output drives a valve, a variable-speed drive or another loop's set point."); continue; }
            if (kind == StructureKinds.Cascade && role == MemberRoles.Master)
            {
                if (drives is not null && drives != OutputDrives.SlaveSp)
                { problems.Add($"{loopId}: in a cascade the master's output drives the slave's set point."); continue; }
                drives = OutputDrives.SlaveSp;
            }
            var parameters = MemberParameters(loopId, m?.Parameters, problems);
            members.Add(new StructureMember(loopId, role, drives, parameters));
        }
        if (members.Count == 0 && problems.Count == 0) problems.Add("Add the loops of the structure.");
        if (members.Count > MaxMembers) problems.Add($"A structure has at most {MaxMembers} loops.");
        if (Shapes.TryGetValue(kind, out var shape)) problems.AddRange(ShapeProblems(kind, shape, members));
        if (kind == "SPLIT_RANGE" && members.Count > 0 && SplitRangeProblem(members) is { } split) problems.Add(split);

        var validFrom = (req.ValidFrom?.UtcDateTime ?? nowUtc);
        validFrom = DateTime.SpecifyKind(validFrom, DateTimeKind.Utc);
        if (validFrom > nowUtc + FutureTolerance)
            problems.Add("The start date cannot be in the future. Save the structure when it starts.");

        var note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim();
        if (note is { Length: > MaxNoteLength }) problems.Add($"The note is longer than {MaxNoteLength} characters.");
        var name = string.IsNullOrWhiteSpace(req.Name) ? DefaultName(kind, members) : req.Name.Trim();
        if (name.Length > MaxNameLength) problems.Add($"The name is longer than {MaxNameLength} characters.");

        var parametersJson = "{}";
        if (req.Parameters is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } p)
        {
            if (p.ValueKind != JsonValueKind.Object) problems.Add("Settings must be a list of names and values.");
            else if ((parametersJson = p.GetRawText()).Length > MaxParametersLength) problems.Add("The settings are too long.");
            else parametersJson = StructureSettings.Check(kind, p, problems);   // CHG-357: the known keys of the kind
        }

        if (problems.Count > 0) throw new StructureValidationException(string.Join(" ", problems));
        return new ValidStructure(kind, name, validFrom, parametersJson, note, members);
    }

    private static IEnumerable<string> ShapeProblems(string kind, (string Role, int Min, int Max)[] shape, IReadOnlyList<StructureMember> members)
    {
        var word = KindWord(kind);
        foreach (var m in members.Where(m => shape.All(s => s.Role != m.Role)))
            yield return $"{m.LoopId}: {Article(word)} has no {RoleWord(m.Role)}. Roles of {Article(word)}: {string.Join(", ", shape.Select(s => RoleWord(s.Role)))}.";
        foreach (var (role, min, max) in shape)
        {
            var n = members.Count(m => m.Role == role);
            if (n < min) yield return min == 1 && max == 1 ? $"{Article(word, true)} needs one {RoleWord(role)}." : $"{Article(word, true)} needs at least {min} {RoleWord(role)}.";
            else if (n > max) yield return max == 1 ? $"{Article(word, true)} has only one {RoleWord(role)}." : $"{Article(word, true)} has at most {max} {RoleWord(role)}.";
        }
    }

    private static string MemberParameters(string loopId, JsonElement? value, List<string> problems)
    {
        if (value is not { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } p) return "{}";
        if (p.ValueKind != JsonValueKind.Object) { problems.Add($"{loopId}: settings must be a list of names and values."); return "{}"; }
        var numbers = new Dictionary<string, double>();
        foreach (var prop in p.EnumerateObject())
        {
            if (!MemberParameterKeys.Contains(prop.Name)) { problems.Add($"{loopId}: '{prop.Name}' is not a setting ({string.Join(", ", MemberParameterKeys)})."); continue; }
            if (prop.Value.ValueKind != JsonValueKind.Number) { problems.Add($"{loopId}: {prop.Name} must be a number."); continue; }
            numbers[prop.Name] = prop.Value.GetDouble();
        }
        foreach (var (lo, hi, label) in new[] { ("scaleLow", "scaleHigh", "scale"), ("splitLow", "splitHigh", "split") })
            if (numbers.TryGetValue(lo, out var a) && numbers.TryGetValue(hi, out var b) && a >= b)
                problems.Add($"{loopId}: the {label} high must be greater than the {label} low.");
        return p.GetRawText();
    }

    private static string DefaultName(string kind, IReadOnlyList<StructureMember> members)
    {
        var word = KindWord(kind);
        var name = members.Count == 0 ? word : $"{char.ToUpperInvariant(word[0])}{word[1..]} {string.Join(" / ", members.Select(m => m.LoopId))}";
        return name.Length > MaxNameLength ? name[..MaxNameLength] : name;
    }

    // ── approval ─────────────────────────────────────────────────────────────

    /// <summary>Admin and SuperAdmin decide alone (the same roles as every Gate Configuration approval).</summary>
    public static string? ElevatedRole(IEnumerable<string> roles) =>
        ConfigStore.SelfApprovingRoles.FirstOrDefault(r => roles.Contains(r, StringComparer.OrdinalIgnoreCase));

    /// <summary>The status a new structure is saved with, and a sentence when it is not what an Admin asked for. CHG-357
    /// (loop types Phase 5): an Admin's structure is confirmed when it is ready (a cascade always is); otherwise it is saved
    /// as proposed with the list of what is missing.</summary>
    public static (string Status, string? Message) InitialStatus(string kind, bool elevated, ReadinessResult readiness)
    {
        if (!elevated) return (StructureStatuses.Proposed, null);
        return readiness.Ready
            ? (StructureStatuses.Confirmed, null)
            : (StructureStatuses.Proposed, $"Saved as proposed: {Article(KindWord(kind))} is not ready to confirm. {readiness.MissingText()}");
    }

    /// <summary>Confirm or reject: a PROPOSED structure, decided by someone other than who proposed or last changed it
    /// (an Admin or SuperAdmin may decide alone).</summary>
    public static void EnsureCanDecide(string status, string createdBy, string? updatedBy, string actor, bool elevated, string action)
    {
        if (status != StructureStatuses.Proposed)
            throw new StructureConflictException($"Only a proposed structure can be {(action == StructureActions.Confirm ? "confirmed" : "rejected")}. This one is {status.ToLowerInvariant()}.");
        if (elevated) return;
        if (string.Equals(createdBy, actor, StringComparison.OrdinalIgnoreCase) || string.Equals(updatedBy, actor, StringComparison.OrdinalIgnoreCase))
            throw new StructureForbiddenException($"You proposed or changed this structure. A different person must {(action == StructureActions.Confirm ? "confirm" : "reject")} it.");
    }

    /// <summary>CHG-357: confirming a structure that is not ready is refused with the plain list of what is missing.</summary>
    public static void EnsureReady(string kind, ReadinessResult readiness)
    {
        if (!readiness.Ready)
            throw new StructureConflictException($"This {KindWord(kind)} cannot be confirmed yet. {readiness.MissingText()}");
    }

    // ── the cascade graph ────────────────────────────────────────────────────

    /// <summary>One active confirmed cascade: master drives the slave's set point.</summary>
    public sealed record CascadeEdge(Guid StructureId, string Name, string Master, string Slave);

    /// <summary>A loop is the slave of at most one active confirmed cascade.</summary>
    public static void EnsureOneMaster(string slave, IEnumerable<CascadeEdge> active)
    {
        var other = active.FirstOrDefault(e => string.Equals(e.Slave, slave, StringComparison.OrdinalIgnoreCase));
        if (other is not null)
            throw new StructureConflictException($"{slave} is already the slave of '{other.Name}' (master {other.Master}). A loop has one master: end that cascade first.");
    }

    /// <summary>The circle the new edge would close (start ... start), or null. Loop ids compare without regard to case.</summary>
    public static IReadOnlyList<string>? FindCircle(string master, string slave, IEnumerable<CascadeEdge> active)
    {
        if (string.Equals(master, slave, StringComparison.OrdinalIgnoreCase)) return new[] { master, master };
        var next = active.GroupBy(e => e.Master, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Slave).ToList(), StringComparer.OrdinalIgnoreCase);
        // Breadth-first from the new slave down the existing master -> slave edges: reaching the new master closes a circle.
        var parent = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [slave] = null };
        var queue = new Queue<string>(new[] { slave });
        while (queue.Count > 0)
        {
            var at = queue.Dequeue();
            if (string.Equals(at, master, StringComparison.OrdinalIgnoreCase))
            {
                var path = new List<string>();
                for (string? p = at; p is not null; p = parent[p]) path.Add(p);
                path.Reverse();                     // slave ... master
                path.Insert(0, master);             // master -> slave ... -> master
                return path;
            }
            foreach (var n in next.GetValueOrDefault(at) ?? new List<string>())
                if (parent.TryAdd(n, at)) queue.Enqueue(n);
        }
        return null;
    }

    public static void EnsureNoCircle(string master, string slave, IEnumerable<CascadeEdge> active)
    {
        if (FindCircle(master, slave, active) is { } circle)
            throw new StructureConflictException($"This cascade would close a circle: {string.Join(" → ", circle)}. A chain of cascades cannot return to its start.");
    }

    /// <summary>The cascade rules for a structure about to be active: one master per slave, no circle.</summary>
    public static void EnsureCascadeFits(IReadOnlyList<StructureMember> members, IReadOnlyList<CascadeEdge> active)
    {
        var master = members.First(m => m.Role == MemberRoles.Master).LoopId;
        var slave = members.First(m => m.Role == MemberRoles.Slave).LoopId;
        EnsureOneMaster(slave, active);
        EnsureNoCircle(master, slave, active);
    }
}
