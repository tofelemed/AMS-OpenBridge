using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.AutoBackfillRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236 Task 5.2, controller rulings: a gap follows its run to RECALCULATED; retired loops are dismissed;
/// the OT source is the single active IOTDB source (or Gaps:OtSourceId); a gap longer than 7 days waits for a person;
/// a row the scheduler or a person has taken is never left dangling by a source-wide merge.</summary>
public class AutoBackfillSchedulerLifecycleTests
{
    private static BackfillRunRow Run(AutoBackfillRig rig, string state, string? error = null)
    {
        var row = new BackfillRunRow
        {
            BackfillId = Guid.NewGuid(), DataSourceId = Ot, LoopIds = new[] { "FIC101" }, State = state,
            Trigger = BackfillTriggers.Auto, Error = error, CreatedAt = rig.Clock.UtcNow.UtcDateTime,
        };
        rig.Runs.Rows.Add(row);
        return row;
    }

    [Fact]
    public async Task A_loading_gap_follows_its_run_and_a_failed_run_is_retried()
    {
        var rig = new AutoBackfillRig();
        DataGap Loading(BackfillRunRow run) => rig.Add("FIC101", rig.NowMs - 3 * Hour - rig.Runs.Rows.Count * Minute,
            rig.NowMs - 2 * Hour, GapStates.Loading, run.BackfillId);
        var done = Loading(Run(rig, BackfillStates.Done, "results too old to recalculate"));
        var failed = Loading(Run(rig, BackfillStates.Failed, "Kafka is not reachable"));
        var cancelled = Loading(Run(rig, BackfillStates.Cancelled));
        var busy = Loading(Run(rig, BackfillStates.Recalculating));
        rig.OtHolds(1.0);

        await rig.CheckAsync();

        rig.Row(done.GapId).Should().BeEquivalentTo(new { State = GapStates.Recalculated, Reason = "results too old to recalculate" });
        rig.Row(cancelled.GapId).State.Should().Be(GapStates.Dismissed, "a person stopped it; Retry puts it back");
        rig.Row(busy.GapId).State.Should().Be(GapStates.Loading);
        rig.Row(failed.GapId).State.Should().Be(GapStates.Waiting);
        rig.Row(failed.GapId).Reason.Should().Contain("Kafka is not reachable");
        rig.Runs.Rows.Should().NotContain(r => r.State == BackfillStates.Queued, "a failed run is retried at the next check");

        rig.Clock.UtcNow += Check;
        await rig.CheckAsync();

        var retry = rig.Runs.Rows.Should().ContainSingle(r => r.State == BackfillStates.Queued).Subject;
        retry.GapIds.Should().Equal(failed.GapId);
        rig.Row(failed.GapId).Should().BeEquivalentTo(new { State = GapStates.Loading, BackfillId = (Guid?)retry.BackfillId });
    }

    [Fact]
    public async Task Gaps_of_a_retired_loop_are_dismissed()
    {
        var rig = new AutoBackfillRig("FIC101");
        rig.Registry.Loops.Add(Bf.Loop("FIC102", active: false));
        var open = rig.Add("FIC102", rig.NowMs - 2 * Hour, null);
        var closed = rig.Add("FIC102", rig.NowMs - 5 * Hour, rig.NowMs - 4 * Hour);
        rig.OtHolds(1.0);

        await rig.CheckAsync();

        foreach (var gap in new[] { open, closed })
            rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Dismissed, Reason = GapReasons.LoopRetired });
        rig.Runs.Rows.Should().BeEmpty();
        rig.Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_one_OT_source_the_gap_waits_and_Gaps_OtSourceId_picks_among_several()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.OtHolds(1.0);
        rig.OtSources.Clear();

        await rig.ChecksAsync(1);
        rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Waiting, Reason = GapReasons.NoOtSource });
        rig.Runs.Rows.Should().BeEmpty();

        var other = Guid.NewGuid();
        rig.OtSources.AddRange(new[] { other, Ot });
        await rig.ChecksAsync(1);
        rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Waiting, Reason = GapReasons.SeveralOtSources });
        rig.Runs.Rows.Should().BeEmpty();

        rig.Options = rig.Options with { OtSourceId = Ot };
        await rig.CheckAsync();
        rig.Runs.Rows.Should().ContainSingle().Which.DataSourceId.Should().Be(Ot);
        rig.Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task A_gap_that_closes_inside_the_load_of_its_open_part_follows_that_run()
    {
        var rig = new AutoBackfillRig { Options = new AutoBackfillOptions(AutoEnabled: true, BackfillOpenGaps: true) };
        var gap = rig.Add("FIC101", rig.NowMs - 2 * Hour, null);
        rig.OtHolds(1.0);
        await rig.CheckAsync();
        var load = rig.Runs.Rows.Should().ContainSingle().Subject;
        load.State = BackfillStates.Loaded;
        await rig.Gaps.ApplyAsync(new[] { GapChange.Close(gap, load.ToMs - Minute) }, default);   // the detector closes it

        rig.Clock.UtcNow += Check;
        await rig.CheckAsync();
        rig.Row(gap.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Loading, BackfillId = (Guid?)load.BackfillId, StartMs = gap.StartMs,
        }, "that load already holds the whole gap");
        rig.Runs.Rows.Should().HaveCount(1);

        load.State = BackfillStates.Done;
        await rig.CheckAsync();
        rig.Row(gap.GapId).State.Should().Be(GapStates.Recalculated);
    }

    [Fact]
    public async Task A_retried_gap_gets_a_new_run_even_when_its_last_run_covered_it()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.OtHolds(1.0);
        await rig.CheckAsync();
        rig.Runs.Rows.Single().State = BackfillStates.Done;
        await rig.CheckAsync();
        rig.Row(gap.GapId).State.Should().Be(GapStates.Recalculated);

        await rig.Gaps.SetStateAsync(gap.GapId, GapStates.Waiting, null, null, default);   // a person's Retry (Task 5.4)
        await rig.CheckAsync();

        rig.Runs.Rows.Should().HaveCount(2);
        rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Loading, BackfillId = (Guid?)rig.Runs.Rows[1].BackfillId });
    }

    [Fact]
    public async Task A_failed_OT_count_leaves_the_gap_waiting_with_its_last_count()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.OtHolds(0.5);
        await rig.ChecksAsync(1);

        rig.Sources.CountFails = new HttpRequestException("connection refused");
        await rig.ChecksAsync(1);

        rig.Row(gap.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Waiting, Reason = GapReasons.OtUnreadable, OtCountLast = (long?)360, OtChecks = 1,
        }, "the unreadable check counts neither as a change nor as the second equal count");
        rig.Runs.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task A_gap_longer_than_7_days_waits_for_a_person()
    {
        var rig = new AutoBackfillRig { Options = new AutoBackfillOptions(AutoEnabled: true, BackfillOpenGaps: true) };
        var gap = rig.Add(null, rig.NowMs - 8 * 24 * Hour, rig.NowMs - Hour);
        var open = rig.Add("FIC101", rig.NowMs - 8 * 24 * Hour, null);
        rig.OtHolds(1.0);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().BeEmpty();
        rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.TooOld, Reason = GapReasons.TooLong(7) });
        rig.Notices.Should().ContainSingle().Which.Reason.Should().Be(GapNotices.TooLong);
        rig.Row(open.GapId).Should().BeEquivalentTo(open, "an open gap that long is not loaded in slices either");
    }

    [Fact]
    public async Task A_gap_that_ended_less_than_10_minutes_ago_waits_for_the_next_check()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - Hour, rig.NowMs - 5 * Minute);
        rig.OtHolds(1.0);

        await rig.CheckAsync();
        rig.Runs.Rows.Should().BeEmpty();
        rig.Row(gap.GapId).State.Should().Be(GapStates.Waiting);

        rig.Clock.UtcNow += Check;
        await rig.CheckAsync();
        rig.Runs.Rows.Should().ContainSingle().Which.ToMs.Should().Be(gap.EndMs!.Value);
    }

    [Fact]
    public async Task A_source_wide_merge_never_orphans_an_open_gap_that_is_being_loaded()
    {
        var live = new GapRig(GapRig.Loops(10));
        var rig = new AutoBackfillRig(live.Store, GapRig.Loops(10))
            { Options = new AutoBackfillOptions(AutoEnabled: true, BackfillOpenGaps: true) };
        rig.OtHolds(1.0);
        var first = await FirstLoopGapThenOthersSilentAsync(live);

        rig.Clock.UtcNow = DateTimeOffset.FromUnixTimeMilliseconds(live.Now);
        await rig.CheckAsync();
        rig.Runs.Rows.Should().ContainSingle().Which.GapIds.Should().Equal(first.GapId);

        await live.RunUntil(live.Now + 3 * Minute);   // the other gaps open 4 min after FIC001's: one merge window

        lock (live.Store.Rows)
        {
            live.Store.Rows.Should().ContainSingle(r => r.LoopId == null && r.EndMs == null, "one whole-source gap");
            live.Store.Rows.Should().NotContain(r => r.LoopId != null, "the loop's own row was replaced, not left open");
        }
    }

    [Fact]
    public async Task A_taken_row_a_merge_replaces_is_merged_into_the_source_wide_row()
    {
        var live = new GapRig(GapRig.Loops(10));
        var rig = new AutoBackfillRig(live.Store, GapRig.Loops(10));
        var taken = await FirstLoopGapThenOthersSilentAsync(live);
        (await live.Store.UpdateAsync(taken with { State = GapStates.Waiting }, GapStates.Open, default))
            .Should().BeTrue();   // taken while open (a person's Retry, Task 5.4)

        await live.RunUntil(live.Now + 3 * Minute);
        DataGap Whole() { lock (live.Store.Rows) return live.Store.Rows.Single(r => r.LoopId == null); }
        live.Store.Rows.Should().Contain(r => r.GapId == taken.GapId, "the merge could not delete a taken row");

        rig.Clock.UtcNow = DateTimeOffset.FromUnixTimeMilliseconds(live.Now);
        await rig.CheckAsync();

        lock (live.Store.Rows) live.Store.Rows.Should().NotContain(r => r.GapId == taken.GapId);
        Whole().StartMs.Should().BeLessThanOrEqualTo(taken.StartMs, "the whole-source row covers the union");
        Whole().EndMs.Should().BeNull("the detector still tracks it and closes it");

        await live.RunUntil(live.Now + Minute, GapRig.Loops(10));   // every loop back
        Whole().State.Should().Be(GapStates.Closed);
    }
}
