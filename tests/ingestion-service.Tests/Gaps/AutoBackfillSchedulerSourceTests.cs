using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.AutoBackfillRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236 Task 5.2 review fixes: a whole-source gap stands for its own source's loops (ingestion.loop_state);
/// a taken row a merge replaced keeps its marker until it is merged; OT readiness counts PV only (controller ruling).</summary>
public class AutoBackfillSchedulerSourceTests
{
    private static readonly string[] OwnLoops = Enumerable.Range(1, 20).Select(i => $"A{i:00}").ToArray();

    /// <summary>Two live sources share the registry: A01..A20 are the gap's source's (its loop_state), B01..B20 another's.</summary>
    private static AutoBackfillRig TwoSources()
    {
        var rig = new AutoBackfillRig("X");
        rig.Registry.Loops.Clear();
        foreach (var id in OwnLoops) rig.Registry.Loops.Add(Bf.Loop(id, area: "a", unit: "u" + id[^1]));
        for (var i = 1; i <= 20; i++) rig.Registry.Loops.Add(Bf.Loop($"B{i:00}", area: "b", unit: "u" + i % 10));
        rig.SourceLoops[Live] = OwnLoops.ToList();
        return rig;
    }

    [Fact]
    public async Task A_whole_source_gap_samples_and_loads_only_the_loops_of_its_own_source()
    {
        var rig = TwoSources();
        var gap = rig.Add(null, rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.Sources.Count = (loop, from, to) => loop.StartsWith('B') ? BackfillTime.Expected(from, to, 5) : 0;

        await rig.ChecksAsync(2);   // the other source's loops are all on the OT side: they must not make it ready
        rig.Sources.Counted.Should().HaveCount(20).And.OnlyContain(c => c.Loop.StartsWith('A'));
        rig.Runs.Rows.Should().BeEmpty();

        rig.Sources.Count = (loop, from, to) => loop.StartsWith('A') ? BackfillTime.Expected(from, to, 5) : 0;
        await rig.CheckAsync();

        rig.Runs.Rows.Should().ContainSingle().Which.LoopIds.Should().Equal(OwnLoops);
        AutoBackfillRules.ScopeOf(gap, rig.Registry.Loops, new HashSet<string>(OwnLoops), rig.NowMs).LoopIds
            .Should().Equal(OwnLoops, "Task 5.4's Retry gets the same scope");
    }

    [Fact]
    public async Task A_source_without_loop_state_rows_loads_no_loop()
    {
        // CHG-253 (replaces the CHG-236 fall back to every active loop): a whole-source gap stands only for the loops
        // that were delivering when it started; without loop_state rows none was.
        var rig = TwoSources();
        rig.SourceLoops[Live] = new List<string>();
        var gap = rig.Add(null, rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.OtHolds(1.0);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().BeEmpty();
        rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Waiting, Reason = GapReasons.NoDeliveringLoops });
    }

    [Fact]
    public async Task A_taken_loading_row_a_merge_replaced_is_still_merged_after_its_run_ends()
    {
        var live = new GapRig(GapRig.Loops(10));
        var rig = new AutoBackfillRig(live.Store, GapRig.Loops(10));
        var taken = await FirstLoopGapThenOthersSilentAsync(live);
        var run = new BackfillRunRow
        {
            BackfillId = Guid.NewGuid(), DataSourceId = Ot, LoopIds = new[] { "FIC001" }, State = BackfillStates.Queued,
            Trigger = BackfillTriggers.Manual, GapIds = new[] { taken.GapId }, CreatedAt = rig.Clock.UtcNow.UtcDateTime,
        };
        rig.Runs.Rows.Add(run);
        (await live.Store.UpdateAsync(taken with { State = GapStates.Loading, BackfillId = run.BackfillId }, GapStates.Open,
            default)).Should().BeTrue();   // Task 5.4's Retry on an open gap

        await live.RunUntil(live.Now + 3 * Minute);   // the merge cannot delete it: marked
        lock (live.Store.Rows) live.Store.Rows.Single(r => r.GapId == taken.GapId).Reason.Should().Be(GapReasons.MergedAway);
        run.State = BackfillStates.Done;

        rig.Clock.UtcNow = DateTimeOffset.FromUnixTimeMilliseconds(live.Now);
        await rig.CheckAsync();

        lock (live.Store.Rows)
        {
            live.Store.Rows.Should().NotContain(r => r.GapId == taken.GapId);
            live.Store.Rows.Should().ContainSingle(r => r.LoopId == null).Which.StartMs.Should().BeLessThanOrEqualTo(taken.StartMs);
        }
    }

    [Fact]
    public async Task The_follow_up_keeps_the_merge_marker_until_the_source_wide_row_is_there()
    {
        var rig = new AutoBackfillRig { Options = new AutoBackfillOptions(AutoEnabled: true, BackfillOpenGaps: true) };
        rig.OtHolds(1.0);
        var runId = Guid.NewGuid();
        var taken = rig.Add("FIC101", rig.NowMs - 2 * Hour, null, GapStates.Loading, runId);
        rig.Runs.Rows.Add(new BackfillRunRow
        {
            BackfillId = runId, DataSourceId = Ot, LoopIds = new[] { "FIC101" }, State = BackfillStates.Failed,
            Error = "boom", Trigger = BackfillTriggers.Manual, GapIds = new[] { taken.GapId },
            CreatedAt = rig.Clock.UtcNow.UtcDateTime,
        });
        await rig.Gaps.ApplyAsync(new[] { GapChange.Delete(taken) }, default);   // a merge whose row is not written yet

        await rig.ChecksAsync(2);

        rig.Row(taken.GapId).Should().BeEquivalentTo(new { State = GapStates.Waiting, Reason = GapReasons.MergedAway },
            "the follow-up moved it on but kept the marker");
        rig.Runs.Rows.Should().HaveCount(1, "a row waiting to be merged is not loaded on its own");

        var whole = rig.Add(null, rig.NowMs - 3 * Hour, null);
        await rig.CheckAsync();

        lock (rig.Gaps.Rows) rig.Gaps.Rows.Should().NotContain(r => r.GapId == taken.GapId);
        rig.Row(whole.GapId).StartMs.Should().Be(whole.StartMs);
    }

    [Fact]
    public async Task A_replaced_row_whose_last_allowed_run_failed_is_merged_without_a_notice()
    {
        var rig = new AutoBackfillRig();
        var runs = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();
        var taken = rig.Add("FIC101", rig.NowMs - 2 * Hour, null, GapStates.Loading, runs[^1]);
        foreach (var id in runs)
            rig.Runs.Rows.Add(new BackfillRunRow
            {
                BackfillId = id, DataSourceId = Ot, LoopIds = new[] { "FIC101" }, State = BackfillStates.Failed,
                Trigger = BackfillTriggers.Auto, GapIds = new[] { taken.GapId }, CreatedAt = rig.Clock.UtcNow.UtcDateTime,
            });
        await rig.Gaps.ApplyAsync(new[] { GapChange.Delete(taken), GapChange.Open(new DataGap
        {
            GapId = Guid.NewGuid(), DataSourceId = Live, StartMs = taken.StartMs - Minute, Origin = GapOrigins.Live,
        }) }, default);

        await rig.CheckAsync();

        lock (rig.Gaps.Rows) rig.Gaps.Rows.Should().NotContain(r => r.GapId == taken.GapId);
        rig.Notices.Should().BeEmpty("the row was merged before its runs were followed, so nobody is asked about it");
    }

    [Fact]
    public async Task SP_stored_only_on_change_still_gives_full_readiness()
    {
        // Controller ruling (corrects Task 1.2): PV is the periodic signal; the OT side may keep SP, OP and MODE only when
        // they change, as MQTT may send them. Real OtHistorySource over a fake OT IoTDB REST endpoint.
        var ot = new IotDbCountSource { PerHour = p => p == "PV" ? 720 : 2 };
        var rig = new AutoBackfillRig { SourceFactory = ot };
        var gap = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().ContainSingle("the PV count is 100 % of the grid at the first check");
        rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Loading, OtCountLast = (long?)720 });
        ot.Sqls.Should().ContainSingle().Which.Should().Contain(".PV ");
    }
}
