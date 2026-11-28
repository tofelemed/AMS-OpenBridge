using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.AutoBackfillRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-228 Task 1.2e (P1): a gap is ready when the OT side holds 95 % of the loop's OWN grid steps. FIC201 is
/// fed on the 10 s grid, FIC101 on the 5 s grid; the OT side holds one sample per 10 s for both.</summary>
public class AutoBackfillSchedulerLoopGridTests
{
    [Fact]
    public async Task Readiness_counts_the_grid_steps_of_the_loops_own_live_source()
    {
        var rig = new AutoBackfillRig("FIC101", "FIC201");
        rig.Sources.Loops = Bf.TwoGrids();
        rig.Sources.Count = (_, from, to) => BackfillTime.Expected(from, to, 10);
        var tenSecond = rig.Add("FIC201", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        var fiveSecond = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour - 10 * Minute);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().ContainSingle().Which.LoopIds.Should().Equal("FIC201");
        rig.Row(tenSecond.GapId).BackfillId.Should().NotBeNull();
        rig.Row(fiveSecond.GapId).BackfillId.Should().BeNull("half of a 5 s grid is not 95 % of it");
    }
}
