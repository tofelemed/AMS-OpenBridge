namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-241 (v2.10.2, owner decision Q1: fill every empty slot): the one slot rule shared by the preview, the runner, the
/// late-sample router and the daily historian check.
/// <list type="bullet">
/// <item>A slot is the epoch-aligned grid step [k*g, (k+1)*g) of the loop's grid g (5 s at Marun).</item>
/// <item>A slot is occupied when our historian holds at least one pv row in it, whatever the row's quality, its time
/// inside the step or where it came from (live or backfilled).</item>
/// <item>A backfill publishes only into empty slots, at most one sample per slot per run, and keeps the sample's raw OT
/// time (never a grid time).</item>
/// </list>
/// Why slots and not timestamps (DEF-1): live and the backfill cut the 5 s steps on different clocks (live on our wall
/// clock, the backfill on OT source time), so their sample times match to the millisecond only by chance. Their slots
/// match. Before v2.10.2 the publisher compared exact milliseconds and wrote 548 samples into an hour whose slots live
/// already held.
/// </summary>
public static class BackfillSlots
{
    /// <summary>The slot width in ms (a grid below 1 s counts as 1 s).</summary>
    public static long GridMs(int gridSeconds) => Math.Max(1, gridSeconds) * 1000L;

    /// <summary>The start of the slot holding <paramref name="tsMs"/> (epoch ms are positive, so / is floor).</summary>
    public static long SlotOf(long tsMs, int gridSeconds)
    {
        var g = GridMs(gridSeconds);
        return tsMs / g * g;
    }

    /// <summary>[first slot start, last slot end): the whole slots that meet [from, to). Our historian is read over this
    /// span, so a slot cut by the edge of the range is judged by every row in it.</summary>
    public static (long FromMs, long ToMs) Cover(long fromMs, long toMs, int gridSeconds) =>
        (SlotOf(fromMs, gridSeconds), SlotOf(toMs - 1, gridSeconds) + GridMs(gridSeconds));

    /// <summary>The slots the timestamps fall in.</summary>
    public static HashSet<long> Occupied(IEnumerable<long> timestamps, int gridSeconds)
    {
        var slots = new HashSet<long>();
        foreach (var ts in timestamps) slots.Add(SlotOf(ts, gridSeconds));
        return slots;
    }

    /// <summary>The occupied slots of a per-slot row count (<see cref="IHistorianPresence.SlotCountsAsync"/>).</summary>
    public static HashSet<long> Occupied(IReadOnlyDictionary<long, int> rowsPerSlot) =>
        rowsPerSlot.Where(kv => kv.Value > 0).Select(kv => kv.Key).ToHashSet();

    /// <summary>Rows per statement of a per-slot count: one row per slot.</summary>
    public const int MaxSlotsPerQuery = 10_000;

    /// <summary>The longest span one per-slot count covers (12 h = 8,640 rows on the 5 s grid).</summary>
    public const long MaxQuerySpanMs = 12 * BackfillTime.HourMs;

    /// <summary>CHG-241/245: the statements of a per-slot count over the whole slots meeting [from, to), each on slot
    /// boundaries and at most 12 h and <see cref="MaxSlotsPerQuery"/> slots long, so every answer stays under IoTDB's
    /// row limit of 10,001. The preview reads slot occupancy this way on both IoTDBs, never raw rows.</summary>
    public static IEnumerable<(long FromMs, long ToMs)> QuerySpans(long fromMs, long toMs, int gridSeconds)
    {
        if (toMs <= fromMs) yield break;
        var g = GridMs(gridSeconds);
        var step = Math.Max(1, Math.Min(MaxQuerySpanMs / g, MaxSlotsPerQuery)) * g;
        var (start, end) = Cover(fromMs, toMs, gridSeconds);
        for (var a = start; a < end; a += step) yield return (a, Math.Min(end, a + step));
    }

    /// <summary>The slot starts that meet [from, to), ascending.</summary>
    public static IEnumerable<long> Meeting(long fromMs, long toMs, int gridSeconds)
    {
        var g = GridMs(gridSeconds);
        for (var s = SlotOf(fromMs, gridSeconds); s < toMs; s += g) yield return s;
    }

    /// <summary>True when every slot that meets [from, to) is occupied: the runner then skips the hour whole and does not
    /// read the OT side.</summary>
    public static bool AllOccupied(long fromMs, long toMs, int gridSeconds, IReadOnlySet<long> occupied)
    {
        foreach (var s in Meeting(fromMs, toMs, gridSeconds))
            if (!occupied.Contains(s)) return false;
        return true;
    }

    /// <summary>The slots one hour chunk [from, to) of a range owns, so that each slot is counted once over the range: the
    /// slots that start inside the chunk and, for the range's first chunk (<paramref name="fromMs"/> equals
    /// <paramref name="rangeFromMs"/>), also the slot the range starts in. For a range on the grid (every manual range:
    /// the panel works in whole minutes) this is exactly the chunk's grid steps, 720 per hour at 5 s.</summary>
    public static IEnumerable<long> Owned(long fromMs, long toMs, long rangeFromMs, int gridSeconds)
    {
        var g = GridMs(gridSeconds);
        var first = fromMs == rangeFromMs ? SlotOf(fromMs, gridSeconds) : SlotOf(fromMs + g - 1, gridSeconds);
        for (var s = first; s < toMs; s += g) yield return s;
    }

    /// <summary>Review M-11: the slots the range cuts: the first one when <paramref name="fromMs"/> is inside a slot, the last
    /// one when <paramref name="toMs"/> is (only gap ranges are off the grid; the panel works in whole minutes). The run
    /// keeps only samples inside [from, to) and joins a slot at its end, taking the newest point at or before it. So a cut
    /// slot can be filled only when OT PV lies in its part inside the range [InsideFrom, InsideTo), and, for a slot cut by
    /// <paramref name="toMs"/>, none lies from <paramref name="toMs"/> to the slot's end inclusive [AfterFrom, AfterTo]
    /// (that newer point would be the joined sample, and it is outside the range). See <see cref="Fillable"/>.</summary>
    public static IEnumerable<CutSlot> CutSlots(long fromMs, long toMs, int gridSeconds)
    {
        if (toMs <= fromMs) yield break;
        var g = GridMs(gridSeconds);
        foreach (var s in new[] { SlotOf(fromMs, gridSeconds), SlotOf(toMs - 1, gridSeconds) }.Distinct())
        {
            var (lo, hi) = (Math.Max(fromMs, s), Math.Min(toMs, s + g));
            if (lo == s && hi == s + g) continue;   // a whole slot
            yield return hi < s + g ? new CutSlot(s, lo, hi, hi, s + g) : new CutSlot(s, lo, hi, null, null);
        }
    }

    /// <summary>The cut-slot rule of <see cref="CutSlots"/>: OT PV inside the range and none after it in the slot.</summary>
    public static bool Fillable(bool pvInside, bool pvAfter) => pvInside && !pvAfter;

    /// <summary>The publish rule. True, and the slot is claimed for this run, when the sample's slot is empty in our
    /// historian and nothing was published into it yet in this run. False means: skip the sample.</summary>
    public static bool TryClaim(long tsMs, int gridSeconds, IReadOnlySet<long> occupied, ISet<long> claimed)
    {
        var slot = SlotOf(tsMs, gridSeconds);
        return !occupied.Contains(slot) && claimed.Add(slot);
    }

    /// <summary>Occupied slots per hour bucket of [from, to), keyed like GROUP BY ([from, to), 1h): from + k h. A slot is
    /// counted once, in the bucket where its part inside the range starts; slots outside the range are ignored.</summary>
    public static Dictionary<long, int> PerHour(IEnumerable<long> occupiedSlots, long fromMs, long toMs, int gridSeconds)
    {
        var perHour = new Dictionary<long, int>();
        var g = GridMs(gridSeconds);
        foreach (var slot in occupiedSlots.Distinct())
        {
            if (slot >= toMs || slot + g <= fromMs) continue;
            var key = fromMs + (Math.Max(slot, fromMs) - fromMs) / BackfillTime.HourMs * BackfillTime.HourMs;
            perHour[key] = perHour.GetValueOrDefault(key) + 1;
        }
        return perHour;
    }
}

/// <summary>Review M-11: a slot the range cuts (<see cref="BackfillSlots.CutSlots"/>): its part inside the range
/// [InsideFromMs, InsideToMs), and, for a slot cut by the range's end, the part after it up to the slot's end inclusive
/// [AfterFromMs, AfterToMs].</summary>
public sealed record CutSlot(long Slot, long InsideFromMs, long InsideToMs, long? AfterFromMs, long? AfterToMs);
