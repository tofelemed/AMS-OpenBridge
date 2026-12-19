namespace Traverse.CplmApi.Data;

/// <summary>
/// Loop types Phase 4 (CHG-343): the cascade pair part of the Loop Events reads (GET events, events/page, events/{id}).
/// A pair problem is one episode, on the loop the engine counted it on; filtering by the affected loop also lists it. The
/// pair columns are read under pair_* aliases and folded into one `pair` object, only on rows that have a structure_id: every
/// other row keeps exactly the keys, order and values it had before.
/// </summary>
public static class EventPairRows
{
    /// <summary>The pair columns, aliased so <see cref="Shape"/> can take them out again (table alias e).</summary>
    public const string Columns = """
        e.structure_id AS pair_structure_id, e.pair_cause AS pair_cause, e.cause_loop_id AS pair_cause_loop_id,
        e.affected_loop_ids AS pair_affected_loop_ids, e.partner_loop_id AS pair_partner_loop_id,
        e.linked_loop_id AS pair_linked_loop_id
        """;

    private static readonly string[] Aliases =
        { "pair_structure_id", "pair_cause", "pair_cause_loop_id", "pair_affected_loop_ids", "pair_partner_loop_id", "pair_linked_loop_id" };

    /// <summary>
    /// "Episodes of this loop" also means the pair episodes it is the affected loop of. The loop id as asked and as registered
    /// (any casing) against affected_loop_ids, an array overlap the partial GIN index idx_cplm_event_frames_affected serves;
    /// <paramref name="alias"/> = the frames table alias ("" for none).
    /// </summary>
    public static string AffectedBy(string alias) => $"""
        {alias}affected_loop_ids && ARRAY(SELECT @loopId::text UNION SELECT lr.loop_id::text FROM cpm.loop_registry lr
                                           WHERE lower(lr.loop_id) = lower(@loopId))
        """;

    /// <summary>
    /// One event row as served: the stored columns in their order without the pair_* aliases, then `pair` when the episode is
    /// a pair problem's - {structureId, cause, causeLoopId, affectedLoopIds, partnerLoopId, thisLoopRole}; thisLoopRole is
    /// AFFECTED when the list was filtered by a loop other than the episode's own, else CAUSE.
    /// </summary>
    public static Dictionary<string, object?> Shape(object row, string? loopFilter)
    {
        var source = (IDictionary<string, object>)row;
        var shaped = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in source)
            if (Array.IndexOf(Aliases, key) < 0) shaped[key] = value;
        if (source.TryGetValue("pair_structure_id", out var sid) && sid is Guid structureId)
        {
            var own = source.TryGetValue("loop_id", out var l) ? l as string : null;
            var affected = !string.IsNullOrWhiteSpace(loopFilter) && !string.Equals(own, loopFilter.Trim(), StringComparison.OrdinalIgnoreCase);
            shaped["pair"] = new Dictionary<string, object?>
            {
                ["structureId"] = structureId,
                ["cause"] = Get(source, "pair_cause"),
                ["causeLoopId"] = Get(source, "pair_cause_loop_id"),
                ["affectedLoopIds"] = Get(source, "pair_affected_loop_ids") as string[] ?? Array.Empty<string>(),
                ["partnerLoopId"] = Get(source, "pair_partner_loop_id"),
                ["thisLoopRole"] = affected ? "AFFECTED" : "CAUSE",
            };
        }
        // CHG-422 (R02 16): an open episode whose finding moved to the cascade partner names it; every other row is as before
        if (Get(source, "pair_linked_loop_id") is string linked) shaped["linkedLoopId"] = linked;
        return shaped;
    }

    private static object? Get(IDictionary<string, object> row, string key) => row.TryGetValue(key, out var v) ? v : null;
}
