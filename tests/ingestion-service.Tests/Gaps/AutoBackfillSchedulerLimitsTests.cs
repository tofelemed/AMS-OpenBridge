using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.AutoBackfillRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236 Task 5.2, coordinator rulings on the review concerns: an attempt limit for failed automatic runs
/// (Gaps:MaxAutoAttempts), source-wide readiness from a sample of loops (Gaps:SourceWideSampleLoops), and the gap scope
/// Task 5.4's Retry starts its MANUAL run with.</summary>
public class AutoBackfillSchedulerLimitsTests
{
    private const string NeedsAPerson = "automatic backfill failed 3 times - needs a person";

    [Fact]
    public async Task After_3_failed_automatic_runs_the_gap_needs_a_person_and_is_notified_once()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.OtHolds(1.0);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await rig.CheckAsync();   // starts a run
            var run = rig.Runs.Rows.Should().ContainSingle(r => r.State == BackfillStates.Queued).Subject;
            run.State = BackfillStates.Failed;
            run.Error = "Kafka is not reachable";
            rig.Clock.UtcNow += Check;
            await rig.CheckAsync();   // follows the failed run
            if (attempt < 3)
            {
                rig.Row(gap.GapId).Reason.Should().StartWith("automatic backfill failed: Kafka");
                // Final review I4: the next attempt waits 15 min x attempt.
                var wait = TimeSpan.FromMinutes(15 * attempt);
                rig.Row(gap.GapId).NextCheckAt.Should().Be((rig.Clock.UtcNow + wait).UtcDateTime);
                rig.Clock.UtcNow += wait - TimeSpan.FromMinutes(1);
                await rig.CheckAsync();
                rig.Runs.Rows.Should().NotContain(r => r.State == BackfillStates.Queued, "not yet {0} later", wait);
                rig.Clock.UtcNow += TimeSpan.FromMinutes(1);
            }
            else rig.Row(gap.GapId).Reason.Should().Be(NeedsAPerson, "the third failure is followed at once");
        }
        await rig.ChecksAsync(4);

        rig.Runs.Rows.Should().HaveCount(3).And.OnlyContain(r => r.State == BackfillStates.Failed);
        rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Waiting, Reason = NeedsAPerson },
            "it stays listed for a person");
        rig.Notices.Should().ContainSingle().Which.Should().Match<(DataGap Gap, string Reason)>(n =>
            n.Gap.GapId == gap.GapId && n.Reason == GapNotices.AutoFailed);
    }

    [Fact]
    public async Task Gaps_MaxAutoAttempts_sets_the_limit_and_every_failed_run_of_the_gap_counts()
    {
        var rig = new AutoBackfillRig
            { Options = new AutoBackfillOptions(AutoEnabled: true, BackfillOpenGaps: true, MaxAutoAttempts: 1) };
        var closed = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour, GapStates.Waiting);
        var open = rig.Add("FIC102", rig.NowMs - 2 * Hour, null);
        foreach (var gap in new[] { closed, open })   // e.g. a person's MANUAL run for it (Task 5.4) that failed
            rig.Runs.Rows.Add(new BackfillRunRow
            {
                BackfillId = Guid.NewGuid(), DataSourceId = Ot, LoopIds = new[] { gap.LoopId! }, State = BackfillStates.Failed,
                Trigger = BackfillTriggers.Manual, GapIds = new[] { gap.GapId }, CreatedAt = rig.Clock.UtcNow.UtcDateTime,
            });
        rig.OtHolds(1.0);

        await rig.ChecksAsync(3);

        rig.Runs.Rows.Should().HaveCount(2, "no automatic run starts for either gap");
        rig.Row(closed.GapId).Should().BeEquivalentTo(new
            { State = GapStates.Waiting, Reason = "automatic backfill failed 1 time - needs a person" });
        rig.Row(open.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Open, BackfillId = (Guid?)null, Reason = "automatic backfill failed 1 time - needs a person",
        }, "an open row keeps its state, so a source-wide merge can still delete it");
        rig.Notices.Select(n => (n.Gap.GapId, n.Reason)).Should().BeEquivalentTo(new[]
        {
            (closed.GapId, GapNotices.AutoFailed), (open.GapId, GapNotices.AutoFailed),
        });
    }

    [Fact]
    public async Task A_failed_load_of_an_open_gap_waits_15_minutes_x_attempt()
    {
        // Final review I4: an open row has no next check of its own; its last failed run sets the wait.
        var rig = new AutoBackfillRig { Options = new AutoBackfillOptions(AutoEnabled: true, BackfillOpenGaps: true) };
        var gap = rig.Add("FIC101", rig.NowMs - 2 * Hour, null);
        rig.OtHolds(1.0);
        await rig.CheckAsync();
        var first = rig.Runs.Rows.Should().ContainSingle().Subject;
        await rig.Runs.TryTransitionAsync(first.BackfillId, BackfillStates.Queued, BackfillStates.Failed, "IoTDB unreachable", default);

        rig.Clock.UtcNow += TimeSpan.FromMinutes(14);
        await rig.CheckAsync();
        rig.Runs.Rows.Should().HaveCount(1, "the first failure waits 15 min");

        rig.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await rig.CheckAsync();
        rig.Runs.Rows.Should().HaveCount(2);
        rig.Row(gap.GapId).State.Should().Be(GapStates.Open);
        AutoBackfillRules.RetryDelay(2).Should().Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task A_run_whose_gaps_a_person_took_meanwhile_is_cancelled()
    {
        // Final review M4: Dismiss wins the race between the check and the gap's move to LOADING.
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.Sources.Count = (_, from, to) =>
        {
            lock (rig.Gaps.Rows) rig.Gaps.Rows[0] = rig.Gaps.Rows[0] with { State = GapStates.Dismissed, Reason = "dismissed by bob" };
            return BackfillTime.Expected(from, to, 5);
        };

        await rig.CheckAsync();

        rig.Runs.Rows.Should().ContainSingle().Which.State.Should().Be(BackfillStates.Cancelled, "nothing waits for it");
        rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Dismissed, BackfillId = (Guid?)null });
    }

    /// <summary>160 loops: 4 areas of 40, 5 units each.</summary>
    private static AutoBackfillRig Plant()
    {
        var rig = new AutoBackfillRig("X");
        rig.Registry.Loops.Clear();
        for (var area = 1; area <= 4; area++)
        for (var i = 1; i <= 40; i++)
            rig.Registry.Loops.Add(Bf.Loop($"L{area}{i:00}", area: $"a{area}", unit: $"u{area}{i % 5}"));
        return rig;
    }

    [Fact]
    public async Task Source_wide_readiness_is_counted_on_10_loops_spread_across_the_source()
    {
        var rig = Plant();
        var gap = rig.Add(null, rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.OtHolds(1.0);

        await rig.CheckAsync();

        rig.Sources.Counted.Should().HaveCount(10, "10 loops x PV, SP, OP = 30 OT queries, not 480");
        var areas = rig.Sources.Counted.Select(c => rig.Registry.Loops.Single(l => l.LoopId == c.Loop).Area).Distinct();
        areas.Should().HaveCount(4, "the sample is spread across the source");
        var run = rig.Runs.Rows.Should().ContainSingle().Subject;
        run.LoopIds.Should().HaveCount(160, "the run itself covers every loop");
        run.GapIds.Should().Equal(gap.GapId);
    }

    [Fact]
    public async Task The_sample_is_the_same_for_a_gap_at_every_check_and_readiness_follows_it()
    {
        var rig = Plant();
        var gap = rig.Add(null, rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        await rig.CheckAsync();   // the OT side is empty
        var sample = rig.Sources.Counted.Select(c => c.Loop).ToHashSet();
        sample.Should().HaveCount(10);

        rig.Sources.Count = (loop, from, to) => sample.Contains(loop) ? 0 : BackfillTime.Expected(from, to, 5);
        rig.Sources.Counted.Clear();
        rig.Clock.UtcNow += Check;
        await rig.CheckAsync();
        rig.Sources.Counted.Select(c => c.Loop).Should().BeEquivalentTo(sample, "the same loops at every check");
        rig.Runs.Rows.Should().BeEmpty("the sampled loops have nothing on the OT side");
        rig.Row(gap.GapId).OtCountLast.Should().Be(0);

        rig.Sources.Count = (loop, from, to) => sample.Contains(loop) ? BackfillTime.Expected(from, to, 5) : 0;
        rig.Clock.UtcNow += Check;
        await rig.CheckAsync();
        rig.Runs.Rows.Should().ContainSingle().Which.LoopIds.Should().HaveCount(160);
        rig.Row(gap.GapId).OtCountLast.Should().Be(7200);
    }

    [Fact]
    public async Task The_store_and_the_scope_give_Task_5_4_the_range_and_loops_of_a_gap()
    {
        var rig = new AutoBackfillRig("FIC101", "FIC102");
        rig.Registry.Loops.Add(Bf.Loop("FIC103", active: false));
        var one = rig.Add("FIC102", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        var all = rig.Add(null, rig.NowMs - 5 * Hour, rig.NowMs - 4 * Hour);
        var open = rig.Add("FIC101", rig.NowMs - Hour, null);

        (await rig.Gaps.GetAsync(one.GapId, default)).Should().BeEquivalentTo(one);
        (await rig.Gaps.GetAsync(Guid.NewGuid(), default)).Should().BeNull();
        var none = new HashSet<string>();
        var delivering = new HashSet<string>(new[] { "FIC101", "FIC102", "FIC103" });   // CHG-253: delivering at its start
        AutoBackfillRules.ScopeOf(one, rig.Registry.Loops, none, rig.NowMs)
            .Should().BeEquivalentTo(new GapScope(new[] { "FIC102" }, one.StartMs, one.EndMs!.Value));
        var whole = AutoBackfillRules.ScopeOf(all, rig.Registry.Loops, delivering, rig.NowMs);
        whole.LoopIds.Should().Equal("FIC101", "FIC102");   // the active ones of the delivering loops
        (whole.FromMs, whole.ToMs).Should().Be((all.StartMs, all.EndMs!.Value));
        AutoBackfillRules.ScopeOf(all, rig.Registry.Loops, none, rig.NowMs).LoopIds
            .Should().BeEmpty("CHG-253: no loop was delivering, so the gap stands for none (no fall back to every loop)");
        AutoBackfillRules.ScopeOf(open, rig.Registry.Loops, none, rig.NowMs).ToMs.Should().Be(rig.NowMs - 10 * Minute,
            "an open gap ends 10 minutes before now, as every backfill range does");
    }
}
