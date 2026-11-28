using FluentAssertions;
using Traverse.IngestionService.Backfill.Gaps;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.GapRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>
/// CHG-236 Task 5.1, fix round 1 (review Important 1): a downtime of ingestion-service itself is the commonest
/// source-wide gap. When 90 % or more of the source's active loops were saved (ingestion.loop_state) more than 10 minutes
/// ago and within 5 minutes of each other, the start opens ONE source-wide STARTUP gap instead of one row per loop.
/// </summary>
public class GapDetectorStartupTests
{
    [Fact]
    public async Task Startup_after_downtime_of_most_loops_gives_one_source_wide_gap()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        var saved = rig.Now - 30 * Minute;                    // the service was down for 30 minutes
        for (var i = 0; i < loops.Length; i++) rig.Detector.Seed(loops[i], saved + i * 1000);
        await rig.Detector.AdoptOpenAsync(default);

        rig.Live(loops);                                      // the source kept sending: every loop is back at once
        var first = rig.Now - 200;
        await rig.RunUntil(rig.Now + 5 * Minute, loops);

        rig.Single().Should().BeEquivalentTo(new
        {
            LoopId = (string?)null, StartMs = saved, EndMs = (long?)first, State = GapStates.Closed,
            Origin = GapOrigins.Startup,
        }, "one All-loops row, not ten per-loop rows");
    }

    [Fact]
    public async Task Startup_with_mixed_saved_times_gives_per_loop_rows()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        foreach (var loop in loops[..5]) rig.Detector.Seed(loop, rig.Now - 30 * Minute);   // half silent for a while
        foreach (var loop in loops[5..]) rig.Detector.Seed(loop, rig.Now - 2 * Minute);    // half sent until just now
        await rig.Detector.AdoptOpenAsync(default);

        rig.Live(loops);
        await rig.RunUntil(rig.Now + 5 * Minute, loops);

        rig.Store.Rows.Should().HaveCount(5).And.OnlyContain(g => g.Origin == GapOrigins.Startup && g.State == GapStates.Closed);
        rig.Store.Rows.Select(g => g.LoopId).Should().BeEquivalentTo(loops[..5]);
    }

    [Fact]
    public async Task Source_down_after_the_restart_keeps_the_source_wide_startup_gap_open_until_90_percent_are_back()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        var saved = rig.Now - 30 * Minute;
        foreach (var loop in loops) rig.Detector.Seed(loop, saved);
        await rig.Detector.AdoptOpenAsync(default);

        await rig.RunUntil(rig.Now + 20 * Minute);           // nothing arrives
        rig.Single().Should().BeEquivalentTo(new
        {
            LoopId = (string?)null, StartMs = saved, EndMs = (long?)null, State = GapStates.Open, Origin = GapOrigins.Startup,
        }, "silent loops are covered by it: no per-loop rows");

        rig.Live(loops[..9]);
        var end = rig.Now - 200;
        await rig.RunUntil(rig.Now + 10_000, loops[..9]);

        rig.Store.Rows.Should().HaveCount(2);
        rig.Store.Rows.Should().ContainSingle(g => g.LoopId == null).Which.EndMs.Should().Be(end);
        rig.Store.Rows.Should().ContainSingle(g => g.LoopId == "FIC010").Which.Should()
            .BeEquivalentTo(new { StartMs = saved, EndMs = (long?)null, Origin = GapOrigins.Startup });
    }
}
