namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>
/// CHG-253 (v2.10.3, owner-approved 2 Dec 2026): the loops a whole-source gap (loop_id NULL) stands for. Plant 29 Nov: a
/// whole-source RECONCILE row took every loop_state row of its source, so 19 loops silent since 18 Nov (each with its
/// own OPEN STARTUP gap, one DISMISSED by the owner) were pulled into an AUTO run that wrote a 26 h island of OT data into
/// them. A whole-source gap now stands only for the loops that were delivering when it started:
/// <list type="bullet">
/// <item>loop_state.last_emitted_ts_ms at or after start - <see cref="DeliveringWithinMs"/>; and</item>
/// <item>no per-loop gap of the same live source in state OPEN or DISMISSED whose range covers the start (no end = open
/// to now).</item>
/// </list>
/// Used by the scheduler, the gap list's Retry and the daily historian check (per hour). The manual Backfill tab's
/// "All loops" (CHG-245) and per-loop gaps do not use it.
/// </summary>
public static class WholeSourceLoops
{
    /// <summary>A loop counts as delivering at a time when its last emitted sample is at most this much older.</summary>
    public const long DeliveringWithinMs = 3_600_000;

    /// <summary>The loops of <paramref name="lastEmitted"/> (loop_state of the live source) delivering at
    /// <paramref name="startMs"/>, less those a per-loop OPEN or DISMISSED row of <paramref name="sourceRows"/> covers there.
    /// Case-insensitive ids.</summary>
    public static IReadOnlySet<string> Delivering(long startMs, IReadOnlyDictionary<string, long> lastEmitted,
        IEnumerable<DataGap> sourceRows)
    {
        var held = sourceRows
            .Where(g => g.LoopId is not null && g.State is GapStates.Open or GapStates.Dismissed
                        && g.StartMs <= startMs && (g.EndMs is null || g.EndMs > startMs))
            .Select(g => g.LoopId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return lastEmitted.Where(l => l.Value >= startMs - DeliveringWithinMs && !held.Contains(l.Key))
            .Select(l => l.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The loops <paramref name="gap"/> (whole-source) stands for, read from loop_state and the gap register.
    /// <paramref name="lastEmitted"/>: loop_state of the gap's source when the caller already holds it.</summary>
    public static async Task<IReadOnlySet<string>> OfAsync(DataGap gap, ILoopFeedState feeds, IDataGapStore gaps,
        CancellationToken ct, IReadOnlyDictionary<string, long>? lastEmitted = null)
    {
        lastEmitted ??= await feeds.LastEmittedAsync(gap.DataSourceId, ct);
        var rows = await gaps.ListOverlappingAsync(gap.DataSourceId, gap.StartMs, gap.StartMs + 1, ct);
        return Delivering(gap.StartMs, lastEmitted, rows);
    }
}
