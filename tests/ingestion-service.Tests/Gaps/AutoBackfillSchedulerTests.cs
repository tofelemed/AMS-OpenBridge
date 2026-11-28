using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.AutoBackfillRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>
/// CHG-236 Task 5.2: every Gaps:CheckEveryMinutes each recorded gap counts its range on the OT side. A run starts when
/// the OT side holds 95 % of the grid steps, or a count above zero is unchanged over two checks. Gaps of one source whose
/// ranges overlap or lie at most 1 h apart share an AUTO run (loops joined, range the union, at most 7 days); every other
/// gap gets a queued run of its own (final review I3). Age (since the gap ended) above 72 h ends the automatic path:
/// TOO_OLD, or NOT_ON_OT when the OT side has nothing.
/// </summary>
public class AutoBackfillSchedulerTests
{
    [Fact]
    public async Task Waits_while_OT_count_is_below_95_percent_and_changing()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);

        foreach (var share in new[] { 0.3, 0.5, 0.9 })
        {
            rig.OtHolds(share);
            await rig.CheckAsync();
            rig.Clock.UtcNow += Check;
        }

        rig.Runs.Rows.Should().BeEmpty();
        rig.Row(gap.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Waiting, OtCountLast = (long?)648, OtChecks = 3, BackfillId = (Guid?)null,
            NextCheckAt = (DateTime?)rig.Clock.UtcNow.UtcDateTime,   // the last check plus 15 min
        });
        rig.Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task Starts_when_OT_count_is_stable_for_two_checks()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.OtHolds(0.5);   // a loop the OT side stores on change only: it never reaches 95 %

        await rig.CheckAsync();
        rig.Runs.Rows.Should().BeEmpty("one count says nothing about whether more is coming");

        rig.Clock.UtcNow += TimeSpan.FromMinutes(10);
        await rig.CheckAsync();
        rig.Runs.Rows.Should().BeEmpty("the gap is not due before its next check");

        rig.Clock.UtcNow += TimeSpan.FromMinutes(5);
        await rig.CheckAsync();

        var run = rig.Runs.Rows.Should().ContainSingle().Subject;
        run.Should().BeEquivalentTo(new
        {
            DataSourceId = Ot, Trigger = BackfillTriggers.Auto, State = BackfillStates.Queued,
            LoopIds = new[] { "FIC101" }, FromMs = gap.StartMs, ToMs = gap.EndMs!.Value, GapIds = new[] { gap.GapId },
            CreatedBy = AutoBackfillScheduler.CreatedBy,
        });
        rig.Row(gap.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Loading, BackfillId = (Guid?)run.BackfillId, OtCountLast = (long?)360, OtChecks = 2,
        });
    }

    [Fact]
    public async Task Starts_when_OT_has_95_percent()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        rig.OtHolds(0.95);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().ContainSingle().Which.GapIds.Should().Equal(gap.GapId);
        rig.Row(gap.GapId).State.Should().Be(GapStates.Loading);
        rig.Sources.Counted.Should().Equal(("FIC101", gap.StartMs, gap.EndMs!.Value));
    }

    [Fact]
    public async Task Due_gaps_share_a_run_only_when_they_overlap_or_lie_within_an_hour()
    {
        var rig = new AutoBackfillRig("FIC101", "FIC102", "FIC103");
        rig.Registry.Loops.Add(Bf.Loop("FIC104", active: false));
        var a = rig.Add("FIC101", rig.NowMs - 6 * Hour, rig.NowMs - 5 * Hour);                     // 2 h before b: alone
        var b = rig.Add("FIC102", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour, GapStates.Waiting);
        var all = rig.Add(null, rig.NowMs - 90 * Minute, rig.NowMs - 60 * Minute);   // 30 min after b: joins it
        rig.OtHolds(1.0);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().HaveCount(2).And.OnlyContain(r => r.State == BackfillStates.Queued && r.Trigger == BackfillTriggers.Auto);
        var first = rig.Runs.Rows[0];
        first.Should().BeEquivalentTo(new { LoopIds = new[] { "FIC101" }, FromMs = a.StartMs, ToMs = a.EndMs!.Value });
        first.GapIds.Should().Equal(a.GapId);
        var joined = rig.Runs.Rows[1];
        joined.LoopIds.Should().Equal("FIC101", "FIC102", "FIC103");   // a whole-source gap stands for every active loop
        (joined.FromMs, joined.ToMs).Should().Be((b.StartMs, all.EndMs!.Value));
        joined.GapIds.Should().BeEquivalentTo(new[] { b.GapId, all.GapId });
        rig.Row(a.GapId).Should().BeEquivalentTo(new { State = GapStates.Loading, BackfillId = (Guid?)first.BackfillId });
        foreach (var gap in new[] { b, all })
            rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Loading, BackfillId = (Guid?)joined.BackfillId });
    }

    [Fact]
    public async Task Gaps_of_different_sources_never_share_a_run()
    {
        var rig = new AutoBackfillRig("FIC101", "FIC102");
        var a = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        var other = rig.Add("FIC102", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour) with { DataSourceId = Guid.NewGuid() };
        lock (rig.Gaps.Rows) rig.Gaps.Rows[^1] = other;   // the same hours, another live source
        rig.OtHolds(1.0);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().HaveCount(2);
        rig.Runs.Rows.Select(r => r.GapIds!.Single()).Should().BeEquivalentTo(new[] { a.GapId, other.GapId });
        rig.Runs.Rows.Select(r => r.LoopIds.Single()).Should().BeEquivalentTo(new[] { "FIC101", "FIC102" });
    }

    [Theory]
    [InlineData(60, 1)]    // exactly 1 h apart: one run
    [InlineData(61, 2)]    // more than 1 h apart: two runs
    [InlineData(-30, 1)]   // overlapping: one run
    public void Grouping_joins_ranges_at_most_an_hour_apart(int gapMinutes, int runs)
    {
        var source = Guid.NewGuid();
        ReadyGap Ready(long from, long to) => new(new DataGap { GapId = Guid.NewGuid(), DataSourceId = source, StartMs = from, EndMs = to },
            GapStates.Closed, new[] { "FIC101" }, from, to);
        var first = Ready(0, Hour);
        var second = Ready(Hour + gapMinutes * Minute, 3 * Hour);

        AutoBackfillRules.Group(new[] { second, first }, 7 * 24 * Hour).Should().HaveCount(runs);
    }

    [Fact]
    public async Task Union_longer_than_7_days_splits_into_queued_runs()
    {
        var rig = new AutoBackfillRig();
        // 100 h long, ended 70 h ago (still automatic) - and a short one that ended an hour ago: 169 h together.
        var old = rig.Add("FIC101", rig.NowMs - 170 * Hour, rig.NowMs - 70 * Hour);
        var recent = rig.Add("FIC102", rig.NowMs - 2 * Hour, rig.NowMs - Hour);
        rig.OtHolds(1.0);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().HaveCount(2).And.OnlyContain(r =>
            r.State == BackfillStates.Queued && r.Trigger == BackfillTriggers.Auto);
        rig.Runs.Rows[0].Should().BeEquivalentTo(new
        {
            LoopIds = new[] { "FIC101" }, FromMs = old.StartMs, ToMs = old.EndMs!.Value, GapIds = new[] { old.GapId },
        });
        rig.Runs.Rows[1].Should().BeEquivalentTo(new
        {
            LoopIds = new[] { "FIC102" }, FromMs = recent.StartMs, ToMs = recent.EndMs!.Value, GapIds = new[] { recent.GapId },
        });
        rig.Runs.Rows.Should().OnlyContain(r => r.ToMs - r.FromMs <= 7 * 24 * Hour);
        rig.Row(old.GapId).BackfillId.Should().Be(rig.Runs.Rows[0].BackfillId);
        rig.Row(recent.GapId).BackfillId.Should().Be(rig.Runs.Rows[1].BackfillId);
    }

    [Fact]
    public async Task Gap_older_than_72h_is_TOO_OLD_and_notified()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 80 * Hour, rig.NowMs - 73 * Hour);
        rig.OtHolds(1.0);   // the data is there, but too far back for an automatic run

        await rig.ChecksAsync(2);

        rig.Runs.Rows.Should().BeEmpty();
        var row = rig.Row(gap.GapId);
        row.State.Should().Be(GapStates.TooOld);
        row.Reason.Should().Contain("72 h");
        rig.Notices.Should().ContainSingle().Which.Should().Match<(DataGap Gap, string Reason)>(n =>
            n.Gap.GapId == gap.GapId && n.Reason == GapNotices.TooOld);
    }

    [Fact]
    public async Task Nothing_on_OT_after_72h_is_NOT_ON_OT_and_notified_once()
    {
        var rig = new AutoBackfillRig();
        var gap = rig.Add("FIC101", rig.NowMs - 75 * Hour, rig.NowMs - 71 * Hour);
        rig.OtHolds(0);

        await rig.ChecksAsync(4);   // 71 h 45 min: still waiting, nothing started on a zero count that does not change
        rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Waiting, OtCountLast = (long?)0, OtChecks = 4 });
        rig.Runs.Rows.Should().BeEmpty();

        await rig.ChecksAsync(8);   // up to 73 h 45 min

        rig.Row(gap.GapId).State.Should().Be(GapStates.NotOnOt);
        rig.Runs.Rows.Should().BeEmpty();
        rig.Notices.Should().ContainSingle().Which.Reason.Should().Be(GapNotices.NotOnOt);
    }

    [Fact]
    public async Task Auto_disabled_records_but_never_starts()
    {
        var rig = new AutoBackfillRig { Options = new AutoBackfillOptions(AutoEnabled: false, BackfillOpenGaps: true) };
        var closed = rig.Add("FIC101", rig.NowMs - 3 * Hour, rig.NowMs - 2 * Hour);
        var open = rig.Add("FIC102", rig.NowMs - 2 * Hour, null);
        rig.OtHolds(1.0);

        await rig.ChecksAsync(3);

        rig.Runs.Rows.Should().BeEmpty();
        rig.Row(closed.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Waiting, OtCountLast = (long?)720, OtChecks = 3, Reason = GapReasons.AutoOff,
        }, "the count is still shown, so a person sees the data is there");
        rig.Row(open.GapId).Should().BeEquivalentTo(open, "an open gap is not touched while the switch is off");
    }

    [Fact]
    public async Task Open_gap_is_loaded_up_to_now_minus_10_min_when_enabled()
    {
        var rig = new AutoBackfillRig { Options = new AutoBackfillOptions(AutoEnabled: true, BackfillOpenGaps: false) };
        var gap = rig.Add("FIC101", rig.NowMs - 2 * Hour, null);   // MQTT down, the OT IoTDB still receiving
        rig.OtHolds(1.0);
        await rig.CheckAsync();
        rig.Runs.Rows.Should().BeEmpty("Gaps:BackfillOpenGaps is off");

        rig.Options = new AutoBackfillOptions(AutoEnabled: true, BackfillOpenGaps: true);
        await rig.CheckAsync();

        var first = rig.Runs.Rows.Should().ContainSingle().Subject;
        first.Should().BeEquivalentTo(new
        {
            LoopIds = new[] { "FIC101" }, FromMs = gap.StartMs, ToMs = rig.NowMs - 10 * Minute, GapIds = new[] { gap.GapId },
        });
        rig.Row(gap.GapId).Should().BeEquivalentTo(gap, "the gap stays OPEN with no run on it until the load is confirmed");

        rig.Clock.UtcNow += Check;
        await rig.CheckAsync();
        rig.Runs.Rows.Should().HaveCount(1, "the first load is still queued");

        first.State = BackfillStates.Loaded;
        rig.Clock.UtcNow += Check;
        await rig.CheckAsync();

        rig.Row(gap.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Open, StartMs = first.ToMs, EndMs = (long?)null, BackfillId = (Guid?)null,
        });
        rig.Runs.Rows.Should().HaveCount(2);
        rig.Runs.Rows[1].Should().BeEquivalentTo(new
        {
            FromMs = first.ToMs, ToMs = rig.NowMs - 10 * Minute, GapIds = new[] { gap.GapId },
        });
    }
}
