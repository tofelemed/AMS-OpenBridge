namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>CHG-236 Task 5.3: the pure rules of the daily historian check. CHG-241: the counts are grid slots held per
/// hour (<see cref="BackfillSlots"/>), and expected is the hour's slots (720 at 5 s).</summary>
public static class ReconcileRules
{
    public const long HourMs = 3_600_000;
    /// <summary>An hour is missing below this share of the expected count.</summary>
    public const double MissingBelow = 0.95;
    /// <summary>The newest hours are left to the live detector.</summary>
    public const int SkipLastHours = 2;
    private const int MinLoopsForSourceWide = 2;

    /// <summary>The checked range: whole hours ending at the last hour boundary that is at least two hours old.</summary>
    public static (long FromMs, long ToMs) Range(long nowMs, int days)
    {
        var to = (nowMs - SkipLastHours * HourMs) / HourMs * HourMs;
        return (to - days * 24L * HourMs, to);
    }

    /// <summary>Hour starts of the window whose count is below 95 % of <paramref name="expected"/>. Hours before the loop's
    /// first data in the window are not missing (the loop did not exist yet); a loop with no data at all gives none.</summary>
    public static List<long> MissingHours(IReadOnlyDictionary<long, int> counts, long fromMs, long toMs, int expected)
    {
        var missing = new List<long>();
        var started = false;
        var below = expected * MissingBelow;
        for (var h = fromMs; h < toMs; h += HourMs)
        {
            var count = counts.TryGetValue(h, out var c) ? c : 0;
            if (!started)
            {
                started = count > 0;   // the first hour with data is partial by nature (a new loop): not checked
                continue;
            }
            if (count < below) missing.Add(h);
        }
        return missing;
    }

    /// <summary>CHG-236 final review (5.3 #3): the expected count assumes a sample at every grid step, which only a
    /// periodic loop gives (the live joiner emits nothing in a step where no member changed). A loop that never reaches
    /// 95 % of <paramref name="expected"/> in any hour of the window is stored on change: it is left out of the check
    /// instead of being reported missing every hour, every day (and loaded again by an AUTO run each time).</summary>
    public static bool NeverFull(IReadOnlyDictionary<long, int> counts, int expected) =>
        !counts.Values.Any(c => c >= expected * MissingBelow);

    /// <summary>The hours in which at least <paramref name="share"/> of the loops are missing (two loops or more).</summary>
    public static HashSet<long> SourceWideHours(IReadOnlyDictionary<string, List<long>> missingByLoop, double share) =>
        SourceWideHours(missingByLoop, share, null);

    /// <summary>CHG-253: as above, but in each hour only the loops <paramref name="deliveringAt"/>(hour start) names are
    /// counted, both as missing and in the total (null = every loop).</summary>
    public static HashSet<long> SourceWideHours(IReadOnlyDictionary<string, List<long>> missingByLoop, double share,
        Func<long, IReadOnlySet<string>>? deliveringAt)
    {
        var wide = new HashSet<long>();
        if (missingByLoop.Count < MinLoopsForSourceWide) return wide;
        foreach (var hour in missingByLoop.Values.SelectMany(h => h).Distinct())
        {
            var counted = deliveringAt?.Invoke(hour);
            var loops = counted is null ? missingByLoop.Keys.ToList() : missingByLoop.Keys.Where(counted.Contains).ToList();
            if (loops.Count < MinLoopsForSourceWide) continue;
            var need = Math.Max(1, (int)Math.Ceiling(share * loops.Count - 1e-9));
            if (loops.Count(l => missingByLoop[l].Contains(hour)) >= need) wide.Add(hour);
        }
        return wide;
    }

    /// <summary>Hour starts whose hour overlaps none of the rows.</summary>
    public static List<long> Uncovered(IEnumerable<long> hours, IEnumerable<DataGap> rows)
    {
        var list = rows.ToList();
        return hours.Where(h => !list.Any(r => r.StartMs < h + HourMs && (r.EndMs is null || r.EndMs > h))).ToList();
    }

    /// <summary>Adjacent hours joined: (start, end) pairs, end exclusive.</summary>
    public static List<(long StartMs, long EndMs)> Join(IEnumerable<long> hours)
    {
        var spans = new List<(long, long)>();
        foreach (var h in hours.Distinct().OrderBy(x => x))
            if (spans.Count > 0 && spans[^1].Item2 == h) spans[^1] = (spans[^1].Item1, h + HourMs);
            else spans.Add((h, h + HourMs));
        return spans;
    }
}
