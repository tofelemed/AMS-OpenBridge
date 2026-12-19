namespace Traverse.IngestionService.Pipeline;

/// <summary>
/// CHG-356 (loop types Phase 5): member signals in the schema 1.1 roles{} block.
/// <para>A member signal (MemberSignals) lives in the Extras bucket like any extension role, so it stays a top-level
/// numeric field and nothing in the 1.0 prefix moves. When the loop holds one, it is also written into roles{} after
/// pv/sp/op/vp/mode with its own sample time, quality and age, exactly as VP is: per-role quality, held flag, age_ms.
/// A member signal the loop has never received is left out (never written as null).</para>
/// <para>Hold rule: members have no age-out (LoopJoiner.Tick: an unchanged value on an on-change source is unchanged,
/// not untrustworthy), so a member signal follows the same rule and no longer one: it is carried only on tuples the
/// loop emits because pv/sp/op/vp/mode advanced. A member signal alone never triggers a tuple and never moves
/// event_ts_ms, so it can never keep a quiet loop alive; on every tuple that carries it, held and age_ms say how stale
/// it is, for the engine to judge. A sample newer than the tuple time shows age_ms 0 (the age is never negative).</para>
/// <para>Seeds and restarts: the state store saves and restores extras, member signals included, with the same
/// live-wins rule as the members (LoopJoiner.Seed).</para>
/// </summary>
public sealed partial class LoopJoiner
{
    /// <summary>One role's observation as of the tuple time (shared by the members and the member signals).</summary>
    private static RoleObservation Observe(Member m, long tupleTs, long heldBefore) => new(
        Value: m.Value, StringValue: null,
        SampleTsMs: m.TsMs, VerifiedTsMs: m.TsMs,
        QualityNative: m.QualityNative, Quality: m.Quality.ToString(),
        Unit: m.Unit,
        Held: heldBefore > 0 && m.TsMs <= heldBefore,
        AgeMs: Math.Max(0, tupleTs - m.TsMs),
        QualityProtocol: m.QualityProtocol);

    /// <summary>Adds every member signal the loop holds; p/i/d/gw and other extras stay out of roles{}.</summary>
    private static void AddMemberSignalRoles(Dictionary<string, RoleObservation> roles, LoopState state,
        long tupleTs, long heldBefore)
    {
        foreach (var role in MemberSignals.Roles)
            if (state.Extras.TryGetValue(role, out var m)) roles[role] = Observe(m, tupleTs, heldBefore);
    }
}
