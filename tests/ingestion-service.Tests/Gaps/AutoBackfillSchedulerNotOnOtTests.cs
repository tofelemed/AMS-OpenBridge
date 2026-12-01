using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.AutoBackfillRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-243 (O-1): a load of an open gap's part that published nothing keeps the range it covered as a CLOSED row
/// in NOT_ON_OT carrying the run id; the open remainder stays OPEN and run-less. Plant case: gap 087159d4 (LIC50303),
/// Retried, read 3, published 0; the start moved on and the retried range vanished from the list.</summary>
public class AutoBackfillSchedulerNotOnOtTests
{
    private readonly AutoBackfillRig _rig = new() { Options = new AutoBackfillOptions(AutoEnabled: false) };

    private BackfillRunRow LoadedRun(DataGap gap, long published, params string[] loops)
    {
        var run = new BackfillRunRow
        {
            BackfillId = Guid.NewGuid(), DataSourceId = Ot, LoopIds = loops.Length == 0 ? new[] { "FIC101" } : loops,
            FromMs = gap.StartMs, ToMs = _rig.NowMs - 10 * Minute, State = BackfillStates.Done, PublishedCount = published,
            Trigger = BackfillTriggers.Manual, GapIds = new[] { gap.GapId }, CreatedAt = _rig.Clock.UtcNow.UtcDateTime,
        };
        _rig.Runs.Rows.Add(run);
        return run;
    }

    private List<DataGap> Others(DataGap gap)
    {
        lock (_rig.Gaps.Rows) return _rig.Gaps.Rows.Where(r => r.GapId != gap.GapId).ToList();
    }

    [Fact]
    public async Task A_retry_of_an_open_gap_that_loaded_nothing_keeps_the_range_as_not_on_OT()
    {
        var gap = _rig.Add("FIC101", _rig.NowMs - 5 * Hour, null);
        var run = LoadedRun(gap, published: 0);

        await _rig.CheckAsync();

        _rig.Row(gap.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Open, StartMs = run.ToMs, EndMs = (long?)null, BackfillId = (Guid?)null, OtChecks = 0,
        }, "the open remainder stays OPEN and run-less (unchanged)");
        Others(gap).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            LoopId = "FIC101", DataSourceId = Live, StartMs = gap.StartMs, EndMs = (long?)run.ToMs, State = GapStates.NotOnOt,
            Reason = GapReasons.NotOnOt, BackfillId = (Guid?)run.BackfillId, Origin = gap.Origin,
        });

        _rig.Clock.UtcNow += Check;
        await _rig.CheckAsync();
        Others(gap).Should().HaveCount(1, "recorded once");
    }

    [Fact]
    public async Task A_load_that_published_for_the_loop_only_moves_the_start()
    {
        var gap = _rig.Add("FIC101", _rig.NowMs - 5 * Hour, null);
        var run = LoadedRun(gap, published: 720);
        _rig.Runs.Hours.Add(new BackfillRunHour(run.BackfillId, "FIC101", gap.StartMs, 0, 720));

        await _rig.CheckAsync();

        _rig.Row(gap.GapId).StartMs.Should().Be(run.ToMs);
        Others(gap).Should().BeEmpty();
    }

    [Fact]
    public async Task A_load_that_published_only_for_other_loops_records_this_loops_range()
    {
        var gap = _rig.Add("FIC102", _rig.NowMs - 5 * Hour, null);
        var run = LoadedRun(gap, 720, "FIC101", "FIC102");
        _rig.Runs.Hours.Add(new BackfillRunHour(run.BackfillId, "FIC101", gap.StartMs, 0, 720));

        await _rig.CheckAsync();

        Others(gap).Should().ContainSingle().Which.Should().BeEquivalentTo(new { LoopId = "FIC102", State = GapStates.NotOnOt });
    }

    [Fact]
    public async Task A_whole_source_gap_is_recorded_only_when_the_load_published_nothing_at_all()
    {
        var empty = _rig.Add(null, _rig.NowMs - 5 * Hour, null);
        var emptyRun = LoadedRun(empty, 0, "FIC101", "FIC102", "FIC103");

        await _rig.CheckAsync();

        Others(empty).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            LoopId = (string?)null, StartMs = empty.StartMs, EndMs = (long?)emptyRun.ToMs, State = GapStates.NotOnOt,
        });

        var rig = new AutoBackfillRig { Options = new AutoBackfillOptions(AutoEnabled: false) };
        var loaded = rig.Add(null, rig.NowMs - 5 * Hour, null);
        rig.Runs.Rows.Add(new BackfillRunRow
        {
            BackfillId = Guid.NewGuid(), DataSourceId = Ot, LoopIds = new[] { "FIC101" }, FromMs = loaded.StartMs,
            ToMs = rig.NowMs - 10 * Minute, State = BackfillStates.Loaded, PublishedCount = 5, Trigger = BackfillTriggers.Manual,
            GapIds = new[] { loaded.GapId }, CreatedAt = rig.Clock.UtcNow.UtcDateTime,
        });
        await rig.CheckAsync();
        lock (rig.Gaps.Rows) rig.Gaps.Rows.Should().ContainSingle();
    }
}
