namespace Traverse.CplmApi.Services.Backfill;

/// <summary>cpm.loop_link rows as (from, to), either direction; a component of the loops is what a recalculation job reads once
/// (Task 3.6: linked loops share a subtask and a series cache).</summary>
public sealed record BackfillLoopLinks(IReadOnlyList<(string From, string To)> Pairs)
{
    public static readonly BackfillLoopLinks None = new(Array.Empty<(string, string)>());
}

/// <summary>
/// How a plan cuts its loop batches (CHG-239, 6.2g). No input at all = the 6.2d sorted cut (a plan of the old release).
/// <see cref="Links"/> = peer-aware batches for a new backfill. <see cref="Recorded"/> = the batches (loop ids per batch, per
/// segment index) an already planned backfill wrote on its parts: the batch positions are kept whatever happened to the loops (a loop
/// gone is removed in place, a batch emptied stays an empty slot, a new loop goes to a trailing batch); <see cref="Warn"/> hears every mismatch.
/// </summary>
public sealed record BackfillBatchingInput(BackfillLoopLinks Links,
    IReadOnlyDictionary<int, IReadOnlyList<IReadOnlyList<string>>>? Recorded = null, Action<string>? Warn = null);

/// <summary>Peer-aware cut of a segment's loops into batches of at most MaxLoopsPerJob (Task 6.2g).</summary>
public static class BackfillLoopBatching
{
    /// <summary>
    /// The batches of one segment. Components (connected over the links, both ends inside the segment) are ordered by their
    /// smallest loop id (ordinal) and packed in that order: a batch is filled until the next component does not fit, then the
    /// next batch starts. A component above the cap is cut into pieces of at most the cap, in id order. With no link inside the
    /// segment the cut is the 6.2d near-equal one (161 loops, cap 20: 8 x 18 + 17), so loops without links behave as before.
    /// </summary>
    public static (IReadOnlyList<IReadOnlyList<BackfillLoop>> Batches, int RecordedSlots) Cut(IReadOnlyList<BackfillLoop> loops, int? maxLoopsPerJob,
        int segment, BackfillBatchingInput input)
    {
        var (batches, recorded) = CutBatches(loops, maxLoopsPerJob, segment, input);
        return (batches, recorded ?? batches.Count);
    }

    /// <summary>The batches, and how many of the leading ones are recorded slots (null = none recorded: all are new).</summary>
    private static (IReadOnlyList<IReadOnlyList<BackfillLoop>>, int?) CutBatches(IReadOnlyList<BackfillLoop> loops, int? maxLoopsPerJob,
        int segment, BackfillBatchingInput input)
    {
        var byId = loops.ToDictionary(l => l.LoopId, StringComparer.Ordinal);
        if (input.Recorded is { } recorded)
        {
            if (recorded.TryGetValue(segment, out var kept)) return (Reconcile(kept, byId, loops, maxLoopsPerJob, segment, input.Warn), kept.Count);
            input.Warn?.Invoke($"segment {segment}: no record of its batches; cut as the sorted cut (loops may repeat or be skipped against parts already submitted)");
            return (BackfillRecalcPlanner.Batches(loops, maxLoopsPerJob), null);
        }
        if (maxLoopsPerJob is not { } max || max < 1 || loops.Count <= max) return (new[] { loops }, null);

        var components = Components(loops, input.Links);
        if (components.All(c => c.Count == 1)) return (BackfillRecalcPlanner.Batches(loops, max), null);
        var units = components.SelectMany(c => c.Chunk(max).Select(p => (IReadOnlyList<BackfillLoop>)p.ToList()))
            .OrderBy(u => u[0].LoopId, StringComparer.Ordinal).ToList();
        var batches = new List<IReadOnlyList<BackfillLoop>>();
        var current = new List<BackfillLoop>();
        foreach (var unit in units)
        {
            if (current.Count > 0 && current.Count + unit.Count > max) { batches.Add(current); current = new List<BackfillLoop>(); }
            current.AddRange(unit);
        }
        if (current.Count > 0) batches.Add(current);
        return (batches, null);
    }

    /// <summary>The recorded batches against the segment's loops now: positions never move. A loop no longer in the segment is
    /// removed in place (an emptied batch stays an empty slot: no job, its chunk number is not reused); a loop not in the record
    /// goes to trailing batch(es) of at most the cap, after the recorded ones. A mismatch is reported once.</summary>
    private static IReadOnlyList<IReadOnlyList<BackfillLoop>> Reconcile(IReadOnlyList<IReadOnlyList<string>> kept,
        Dictionary<string, BackfillLoop> byId, IReadOnlyList<BackfillLoop> loops, int? maxLoopsPerJob, int segment, Action<string>? warn)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var batches = kept.Select(b => (IReadOnlyList<BackfillLoop>)b.Where(id => byId.ContainsKey(id) && seen.Add(id)).Select(id => byId[id]).ToList()).ToList();
        var removed = kept.SelectMany(b => b).Distinct(StringComparer.Ordinal).Where(id => !byId.ContainsKey(id)).ToList();
        var added = loops.Where(l => !seen.Contains(l.LoopId)).OrderBy(l => l.LoopId, StringComparer.Ordinal).ToList();
        var cap = maxLoopsPerJob is >= 1 ? maxLoopsPerJob.Value : Math.Max(1, added.Count);
        foreach (var piece in added.Chunk(cap)) batches.Add(piece.ToList());
        if (removed.Count > 0 || added.Count > 0)
            warn?.Invoke($"segment {segment}: loops changed since it was planned; recorded batches kept, removed {removed.Count} loop(s) ({string.Join(", ", removed.Take(20))}), added {added.Count} loop(s) ({string.Join(", ", added.Take(20).Select(l => l.LoopId))}) in a trailing batch");
        return batches;
    }

    /// <summary>The connected components, each in loop-id order, ordered by their smallest loop id.</summary>
    public static IReadOnlyList<List<BackfillLoop>> Components(IReadOnlyList<BackfillLoop> loops, BackfillLoopLinks links)
    {
        var parent = loops.ToDictionary(l => l.LoopId, l => l.LoopId, StringComparer.Ordinal);
        string Find(string x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        foreach (var (a, b) in links.Pairs)
        {
            if (!parent.ContainsKey(a) || !parent.ContainsKey(b)) continue;
            var (ra, rb) = (Find(a), Find(b));
            if (ra != rb) parent[string.CompareOrdinal(ra, rb) < 0 ? rb : ra] = string.CompareOrdinal(ra, rb) < 0 ? ra : rb;
        }
        return loops.OrderBy(l => l.LoopId, StringComparer.Ordinal).GroupBy(l => Find(l.LoopId), StringComparer.Ordinal)
            .Select(g => g.ToList()).OrderBy(c => c[0].LoopId, StringComparer.Ordinal).ToList();
    }
}
