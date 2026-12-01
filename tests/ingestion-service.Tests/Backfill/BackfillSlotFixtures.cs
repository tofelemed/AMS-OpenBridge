using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>
/// CHG-241 (DEF-1): a plant hour of loop FIC101 on the 5 s grid, from <see cref="Bf.FromMs"/> (08:00Z, on the grid).
/// <list type="bullet">
/// <item>OT side as at Marun: PV every 1,500 ms from +700 ms (2,400 points in the hour, plus 10 s past it); SP 45, OP 30
/// and MODE only as seeds 3 h 20 min before (members stored on change). PV never sits on a 5 s boundary, so the offline
/// join gives exactly one sample per slot: the newest PV in it.</item>
/// <item>Live rows are built per slot and lie OFF the grid: a slot left empty, a slot with one row (the PV 1.5 s before
/// the joiner's, or, for "coincide" slots, the joiner's exact millisecond) or a doubled slot (the PVs 1.5 s and 3 s
/// before the joiner's). Every slot holds at least three PVs, so those rows stay inside their slot.</item>
/// </list>
/// </summary>
internal static class PlantHour
{
    public const string LoopId = "FIC101";
    public const int Grid = 5;
    public const int Slots = 720;
    public static long From => Bf.FromMs;
    public static long To => Bf.FromMs + Bf.Hour;
    public static readonly long SeedTs = Bf.FromMs - (3 * Bf.Hour + 20 * 60_000);

    /// <summary>The OT points of [from, to + 10 s), seeds first.</summary>
    public static List<OtParameterPoint> Ot(long from, long to)
    {
        var points = new List<OtParameterPoint>
        {
            new("SP", from - (3 * Bf.Hour + 20 * 60_000), 45.0, "45.0", "GOOD"),
            new("OP", from - (3 * Bf.Hour + 20 * 60_000), 30.0, "30.0", "GOOD"),
            new("MODE", from - (3 * Bf.Hour + 20 * 60_000), 1, "1", "GOOD"),
        };
        for (var t = from + 700; t < to + 10_000; t += 1500) points.Add(new OtParameterPoint("PV", t, 40 + t % 7, null, "GOOD"));
        return points;
    }

    /// <summary>The offline join's sample time per slot start of [from, to) (one per slot).</summary>
    public static Dictionary<long, long> TupleBySlot(IEnumerable<OtParameterPoint> points, long from, long to) =>
        BackfillJoiner.Join(Bf.Loop(LoopId), "", points.OrderBy(p => p.TsMs), from, to, new LoopIngestConfig().Resolve(), "x")
            .ToDictionary(t => BackfillSlots.SlotOf(t.EventTsMs, Grid), t => t.EventTsMs);

    /// <summary>Live rows over the slots of <paramref name="tupleBySlot"/>: <paramref name="empty"/> slots spread over the
    /// hour stay empty; of the others, the first <paramref name="doubled"/> hold two rows and the next
    /// <paramref name="coincide"/> hold the joiner's exact millisecond; the rest hold the PV 1.5 s before it.</summary>
    public static List<long> LiveRows(IReadOnlyDictionary<long, long> tupleBySlot, int empty, int doubled, int coincide)
    {
        var slots = tupleBySlot.Keys.Order().ToList();
        var emptyAt = Enumerable.Range(0, empty).Select(i => slots[i * slots.Count / empty]).ToHashSet();
        var rows = new List<long>();
        var n = 0;
        foreach (var slot in slots.Where(s => !emptyAt.Contains(s)))
        {
            var ts = tupleBySlot[slot];
            if (n < doubled) rows.AddRange(new[] { ts - 1500, ts - 3000 });
            else rows.Add(n < doubled + coincide ? ts : ts - 1500);
            n++;
        }
        return rows;
    }

    /// <summary>What the v2.10.1 rule published: every joined sample whose exact millisecond we did not hold.</summary>
    public static int OldRulePublishes(IReadOnlyDictionary<long, long> tupleBySlot, IReadOnlyCollection<long> live)
    {
        var held = live.ToHashSet();
        return tupleBySlot.Values.Count(ts => !held.Contains(ts));
    }

    public static HashSet<long> SlotsOf(IEnumerable<long> ts) => BackfillSlots.Occupied(ts, Grid);
}
