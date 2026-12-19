namespace Traverse.IngestionService.Pipeline;

/// <summary>
/// CHG-356 (loop types Phase 5): the member-signal vocabulary, the extra DCS signals a ratio, split range, override or
/// feedforward loop needs beside its own PV/SP/OP/VP/MODE (contracts/loop-roles/v1.json "member_signals"). In
/// contract order; the order is the order they are written in the tuple's roles{} block.
/// <list type="bullet">
/// <item>No default leaf names: they are deliberately NOT in LoopIngestConfig.DefaultParamRoles. The plant maps its own
/// DCS leaves through the data source's param_roles (e.g. {"VPB":"vp_b","SEL":"sel","FF":"ff"}); until then such a
/// leaf dead-letters as UNKNOWN_PARAMETER exactly as before.</item>
/// <item>A mapped member signal rides the tuple as a top-level numeric extra like p/i/d/gw (the 1.0 prefix never
/// changes), and is also written into roles{} with its own sample time, quality and age (LoopJoiner.MemberSignals.cs).
/// It never gates emission, never moves event_ts_ms and never enters the tuple's overall quality.</item>
/// </list>
/// </summary>
public static class MemberSignals
{
    public const string WildFlow = "wild_flow";
    public const string RatioSp = "ratio_sp";
    public const string VpB = "vp_b";
    public const string Sel = "sel";
    public const string Ff = "ff";
    public const string FfOn = "ff_on";

    /// <summary>The six canonical roles, in contract order.</summary>
    public static readonly IReadOnlyList<string> Roles = new[] { WildFlow, RatioSp, VpB, Sel, Ff, FfOn };

    private static readonly HashSet<string> All = new(Roles, StringComparer.Ordinal);
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { Sel, FfOn };

    /// <summary>True for a canonical member-signal role (lowercase, as the mapper produces it).</summary>
    public static bool IsMemberSignal(string role) => All.Contains(role);

    /// <summary>True for the 1 / 0 flags (sel, ff_on); the rest are analogue values.</summary>
    public static bool IsFlag(string role) => Flags.Contains(role);
}
