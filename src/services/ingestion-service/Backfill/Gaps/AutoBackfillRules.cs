using System.Globalization;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>CHG-236 Task 5.2 settings (Gaps:* in configuration; owner decision 14 values). Out-of-range values fall back
/// to the defaults.</summary>
/// <param name="AutoEnabled">Gaps:AutoEnabled, the master switch. False (shipped): gaps are recorded, listed and their OT
/// counts checked, but no run starts.</param>
/// <param name="CheckEveryMinutes">Gaps:CheckEveryMinutes: how often each recorded gap counts its range on the OT side.</param>
/// <param name="AutoMaxAgeHours">Gaps:AutoMaxAgeHours: a gap that ended longer ago leaves the automatic path (TOO_OLD, or
/// NOT_ON_OT when the OT side has nothing), with a notification.</param>
/// <param name="BackfillOpenGaps">Gaps:BackfillOpenGaps: load a gap that is still open (MQTT down while the OT IoTDB keeps
/// receiving) up to now - 10 min at each check.</param>
/// <param name="OtSourceId">Gaps:OtSourceId: the OT IoTDB data source to read when several are active.</param>
/// <param name="StartShare">Gaps:AutoStartShare: a run starts once the OT side holds this share of the grid steps.</param>
/// <param name="MaxAutoAttempts">Gaps:MaxAutoAttempts: after this many FAILED runs carrying a gap, no automatic run starts
/// for it any more; it stays listed for a person, notified once.</param>
/// <param name="SourceWideSampleLoops">Gaps:SourceWideSampleLoops: a whole-source gap decides its OT readiness from this
/// many active loops, spread across the source (its run still covers every loop).</param>
public sealed record AutoBackfillOptions(
    bool AutoEnabled = false, int CheckEveryMinutes = 15, int AutoMaxAgeHours = 72, bool BackfillOpenGaps = false,
    Guid? OtSourceId = null, double StartShare = 0.95, int MaxAutoAttempts = 3, int SourceWideSampleLoops = 10)
{
    public static AutoBackfillOptions From(IConfiguration c) => new(
        IsTrue(c["Gaps:AutoEnabled"]),
        Int(c, "Gaps:CheckEveryMinutes", 15),
        Int(c, "Gaps:AutoMaxAgeHours", 72),
        IsTrue(c["Gaps:BackfillOpenGaps"]),
        Guid.TryParse(c["Gaps:OtSourceId"], out var id) && id != Guid.Empty ? id : null,
        double.TryParse(c["Gaps:AutoStartShare"], NumberStyles.Float, CultureInfo.InvariantCulture, out var share)
            && share is > 0 and <= 1 ? share : 0.95,
        Int(c, "Gaps:MaxAutoAttempts", 3),
        Int(c, "Gaps:SourceWideSampleLoops", 10));

    private static bool IsTrue(string? v) => string.Equals(v?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static int Int(IConfiguration c, string key, int fallback) =>
        int.TryParse(c[key], out var v) && v > 0 ? v : fallback;
}

/// <summary>A gap whose OT data is there, with the range and loops its run must load.</summary>
/// <param name="Gap">The row as it will be stored (its new OT count included).</param>
/// <param name="ExpectedState">The state it was read in (the write is a compare-and-set on it).</param>
public sealed record ReadyGap(DataGap Gap, string ExpectedState, IReadOnlyList<string> LoopIds, long FromMs, long ToMs);

/// <summary>What a backfill of one gap loads: the loops it stands for and its range (Task 5.4's Retry starts a MANUAL run
/// with it).</summary>
public sealed record GapScope(IReadOnlyList<string> LoopIds, long FromMs, long ToMs);

/// <summary>One AUTO run: the gaps it carries, their loops joined and the union of their ranges.</summary>
public sealed record RunPlan(IReadOnlyList<ReadyGap> Gaps, string[] LoopIds, long FromMs, long ToMs);

/// <summary>CHG-236 Task 5.2: the start rule and the grouping of ready gaps into runs (pure).</summary>
public static class AutoBackfillRules
{
    /// <summary>Start when the OT side holds <paramref name="share"/> of the expected grid steps, or when its count is
    /// above zero and the same as at the previous check (nothing more is coming: a loop stored on change only never
    /// reaches the share). <paramref name="previous"/> is null for an open gap, whose range grows at every check.</summary>
    public static bool IsReady(long count, long expected, long? previous, double share) =>
        count > 0 && (count >= share * expected || previous == count);

    /// <summary>CHG-236 final review I3: two gaps share an AUTO run only when their ranges overlap or lie at most this
    /// far apart. Every loop of a run is recalculated over the whole run range (RECALCULATE_ALL), so unrelated gaps must
    /// not be joined.</summary>
    public const long JoinWithinMs = 3_600_000;

    /// <summary>CHG-236 final review I4: the wait after the <paramref name="failedAttempts"/>-th failed automatic run of a
    /// gap before the next one, 15 min x attempt.</summary>
    public static TimeSpan RetryDelay(int failedAttempts) => TimeSpan.FromMinutes(15 * Math.Max(1, failedAttempts));

    /// <summary>Ready gaps grouped into runs, oldest run first (each queued behind the one before). A gap joins the current
    /// run only when it belongs to the same live source, its range overlaps the run's or starts at most
    /// <see cref="JoinWithinMs"/> after it ends, and the union stays within <paramref name="maxSpanMs"/>; any other gap
    /// opens a run of its own (final review I3).</summary>
    public static IReadOnlyList<RunPlan> Group(IEnumerable<ReadyGap> ready, long maxSpanMs)
    {
        var plans = new List<RunPlan>();
        var group = new List<ReadyGap>();
        long from = 0, to = 0;
        foreach (var gap in ready.OrderBy(r => r.Gap.DataSourceId).ThenBy(r => r.FromMs).ThenBy(r => r.ToMs))
        {
            var joins = group.Count > 0 && gap.Gap.DataSourceId == group[0].Gap.DataSourceId
                        && gap.FromMs - to <= JoinWithinMs && Math.Max(to, gap.ToMs) - from <= maxSpanMs;
            if (group.Count > 0 && !joins)
            {
                plans.Add(Plan(group));
                group = new List<ReadyGap>();
            }
            if (group.Count == 0) (from, to) = (gap.FromMs, gap.ToMs);
            else to = Math.Max(to, gap.ToMs);
            group.Add(gap);
        }
        if (group.Count > 0) plans.Add(Plan(group));
        return plans.OrderBy(p => p.FromMs).ThenBy(p => p.ToMs).ToList();
    }

    /// <summary>The loops a gap stands for: its own loop; for a whole-source gap, the active registry loops among
    /// <paramref name="delivering"/> (CHG-253: <see cref="WholeSourceLoops"/>, the loops delivering when it started). An
    /// empty set means none: the CHG-236 fall back to every active loop is gone.</summary>
    public static IReadOnlyList<string> LoopsOf(DataGap gap, IReadOnlyList<RegistryLoop> registry,
        IReadOnlySet<string> delivering) => gap.LoopId is { } id
        ? new[] { id }
        : BackfillRequest.Normalize(registry.Where(l => l.IsActive && delivering.Contains(l.LoopId)).Select(l => l.LoopId));

    /// <summary>The active registry loops of <paramref name="sourceLoops"/>, or every active loop when the set is empty;
    /// normalised as a run stores them. CHG-245's "All loops" of the backfill panel passes an empty set (every active
    /// loop, the owner's choice); a whole-source gap does not use it (CHG-253, <see cref="LoopsOf"/>).</summary>
    public static string[] ActiveLoops(IReadOnlyList<RegistryLoop> registry, IReadOnlySet<string> sourceLoops) =>
        BackfillRequest.Normalize(registry
            .Where(l => l.IsActive && (sourceLoops.Count == 0 || sourceLoops.Contains(l.LoopId))).Select(l => l.LoopId));

    /// <summary>The loops and range a backfill of the gap loads: [start, end), or for an open gap up to
    /// <see cref="BackfillOptions.MinEndAge"/> before now (a backfill never races the live feed). Task 5.4's Retry
    /// passes the same <paramref name="delivering"/> as the scheduler (<see cref="WholeSourceLoops.OfAsync"/>).</summary>
    public static GapScope ScopeOf(DataGap gap, IReadOnlyList<RegistryLoop> registry, IReadOnlySet<string> delivering,
        long nowMs) => new(
        LoopsOf(gap, registry, delivering), gap.StartMs,
        gap.EndMs ?? nowMs - (long)BackfillOptions.MinEndAge.TotalMilliseconds);

    /// <summary>At most <paramref name="size"/> of the loops, spread across the source: sorted by site, area, unit and
    /// loop, then evenly spaced around that order from an offset taken from the gap id (the same loops at every check of
    /// one gap, so the "unchanged over two checks" rule compares like with like).</summary>
    public static IReadOnlyList<RegistryLoop> Sample(IReadOnlyList<RegistryLoop> loops, int size, Guid gapId)
    {
        if (loops.Count <= size) return loops;
        var ordered = loops.OrderBy(l => l.Site, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Area ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Unit ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.LoopId, StringComparer.OrdinalIgnoreCase).ToList();
        var offset = (int)(BitConverter.ToUInt32(gapId.ToByteArray(), 0) % (uint)ordered.Count);
        return Enumerable.Range(0, size)
            .Select(j => ordered[(offset + (int)((long)j * ordered.Count / size)) % ordered.Count]).ToList();
    }

    private static RunPlan Plan(List<ReadyGap> group) => new(group,
        BackfillRequest.Normalize(group.SelectMany(g => g.LoopIds)), group.Min(g => g.FromMs), group.Max(g => g.ToMs));
}
