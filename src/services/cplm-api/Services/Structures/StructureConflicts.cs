// CHG-357 (loop types Phase 5: ratio, split range, override, feedforward): the rules checked when a structure becomes active
// (confirmed, or saved by an Admin as confirmed), in the style of the cascade's one-master rule. Pure; the store reads the
// active confirmed memberships of the member loops in one query.
//   - A loop takes its set point from one place: not the slave of an active cascade AND the ratio slave of an active ratio,
//     nor the ratio slave of two ratios (cascade-to-cascade keeps its own one-master message, EnsureOneMaster).
//   - A loop is the controller (MASTER) of at most one active split range.
//   - A loop is a candidate of at most one active override.
//   - A loop is the controlled loop (SLAVE) of at most one active feedforward.
// A loop may be a cascade slave and a split-range controller at once (a CAS-SPLIT loop).
namespace Traverse.CplmApi.Services.Structures;

public static class StructureConflicts
{
    /// <summary>One member of an active confirmed structure.</summary>
    public sealed record ActiveMember(Guid StructureId, string Name, string Kind, string LoopId, string Role);

    /// <summary>The roles the conflict rules look at (the store reads only these).</summary>
    public static readonly string[] Roles = { MemberRoles.Master, MemberRoles.Slave, "RATIO_SLAVE", "CANDIDATE" };

    private static bool TakesSetPoint(string kind, string role) =>
        (kind == StructureKinds.Cascade && role == MemberRoles.Slave) || (kind == "RATIO" && role == "RATIO_SLAVE");

    /// <summary>Every conflict of the new structure with the active ones, one plain sentence each.</summary>
    public static IReadOnlyList<string> Problems(string kind, IEnumerable<StructureMember> members, IEnumerable<ActiveMember> active)
    {
        var others = active.ToList();
        var problems = new List<string>();
        foreach (var m in members)
        {
            var same = others.Where(a => string.Equals(a.LoopId, m.LoopId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (TakesSetPoint(kind, m.Role))
                foreach (var a in same.Where(a => TakesSetPoint(a.Kind, a.Role)))
                {
                    if (kind == StructureKinds.Cascade && a.Kind == StructureKinds.Cascade) continue;   // EnsureOneMaster says it
                    problems.Add($"{m.LoopId} already takes its set point from '{a.Name}'. A loop takes its set point from one place: end that structure first.");
                }
            if (kind == "SPLIT_RANGE" && m.Role == MemberRoles.Master)
                foreach (var a in same.Where(a => a.Kind == "SPLIT_RANGE" && a.Role == MemberRoles.Master))
                    problems.Add($"{m.LoopId} is already the controller of the split range '{a.Name}'. End that split range first.");
            if (kind == "OVERRIDE" && m.Role == "CANDIDATE")
                foreach (var a in same.Where(a => a.Kind == "OVERRIDE" && a.Role == "CANDIDATE"))
                    problems.Add($"{m.LoopId} is already in the override '{a.Name}'. A loop is in one override: end that one first.");
            if (kind == "FEEDFORWARD" && m.Role == MemberRoles.Slave)
                foreach (var a in same.Where(a => a.Kind == "FEEDFORWARD" && a.Role == MemberRoles.Slave))
                    problems.Add($"{m.LoopId} already has the feedforward '{a.Name}'. A loop has one feedforward: end that one first.");
        }
        return problems.Distinct(StringComparer.Ordinal).ToList();
    }

    public static void EnsureFits(string kind, IEnumerable<StructureMember> members, IEnumerable<ActiveMember> active)
    {
        var problems = Problems(kind, members, active);
        if (problems.Count > 0) throw new StructureConflictException(string.Join(" ", problems));
    }
}
