using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-241: the late-sample router uses the same slot rule as the runner (one sample per empty slot, never into a
/// slot we hold), where v2.10.1 compared exact milliseconds.</summary>
[Collection("late-samples")]
public class LateSampleRouterSlotTests
{
    private readonly LateRig _rig = new();
    private static readonly long T = LateRig.T;

    /// <summary>A late burst at the plant's density: PV every 1.5 s from +700 ms to the end of the hour.</summary>
    private static List<OtParameterPoint> DenseBurst()
    {
        var points = new List<OtParameterPoint>();
        for (var t = T + 700; t < T + Bf.Hour; t += 1500) points.Add(new OtParameterPoint("PV", t, 40, null, "GOOD"));
        return points;
    }

    [Fact]
    public async Task Late_flush_fills_only_the_empty_slots()
    {
        _rig.SeedRow(T - LateRig.Min);   // SP, OP and MODE come from our row before the burst
        var points = DenseBurst();
        var tupleBySlot = _rig.Expected(points).ToDictionary(ts => BackfillSlots.SlotOf(ts, 5), ts => ts);
        tupleBySlot.Should().HaveCount(720);
        var live = PlantHour.LiveRows(tupleBySlot, empty: 90, doubled: 38, coincide: 0);   // 668 rows in 630 slots
        _rig.Ours.Add("FIC101", live);
        var router = _rig.Router();
        LateRig.Offer(router, points);

        await _rig.At(router, TimeSpan.Zero);
        await _rig.At(router, TimeSpan.FromSeconds(60));

        var sentSlots = _rig.Publisher.Delivered.Select(t => BackfillSlots.SlotOf(t.EventTsMs, 5)).ToList();
        sentSlots.Should().HaveCount(90).And.OnlyHaveUniqueItems().And.NotIntersectWith(PlantHour.SlotsOf(live));
        var run = _rig.LateRuns().Should().ContainSingle().Subject;
        _rig.Row(run.BackfillId).Should().BeEquivalentTo(new { PublishedCount = 90L, SkippedCount = 630L });
        _rig.Store.Hours.Should().ContainSingle().Which.Should()
            .Be(new BackfillRunHour(run.BackfillId, "FIC101", T, HeldBefore: 668, Published: 90));
    }

    [Fact]
    public async Task A_later_flush_never_sends_into_a_slot_this_run_already_filled()
    {
        _rig.SeedRow(T - LateRig.Min);
        var router = _rig.Router();
        // First flush: one PV at +1 s. Second flush: a late SP 2 s later, in the same slot, before the writer lands it.
        LateRig.Offer(router, new[] { new OtParameterPoint("PV", T + 1000, 40, null, "GOOD") });
        await _rig.At(router, TimeSpan.Zero);
        await _rig.At(router, TimeSpan.FromSeconds(60));
        _rig.Publisher.Delivered.Should().ContainSingle();

        LateRig.Offer(router, new[] { new OtParameterPoint("SP", T + 3000, 43, null, "GOOD") });
        await _rig.At(router, TimeSpan.FromSeconds(120));

        _rig.Publisher.Delivered.Should().ContainSingle("slot [T, T + 5 s) already got this run's sample");
    }
}
