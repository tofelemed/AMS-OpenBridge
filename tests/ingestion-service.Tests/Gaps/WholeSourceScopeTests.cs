using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.AutoBackfillRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-253 (v2.10.3, plant 29 Nov): a whole-source gap stands only for the loops that were delivering when it
/// started: loop_state.last_emitted_ts_ms at most 1 h before its start, and no OPEN or DISMISSED per-loop gap of the same
/// live source covering its start. The plant row pulled in 19 loops silent since 18 Nov and wrote a 26 h island of OT
/// data into them. Loops A and B deliver; S went silent days before the gap.</summary>
public class WholeSourceScopeTests
{
    private const long Day = 24 * Hour;

    /// <summary>A (T - 10 min), B (T - 10 days), C (T - 5 min); every loop on the OT side; T = now - 3 h.</summary>
    private static (AutoBackfillRig Rig, long T) Rig(params string[] loops)
    {
        var rig = new AutoBackfillRig(loops.Length == 0 ? new[] { "A", "B", "C" } : loops);
        var t = rig.NowMs - 3 * Hour;
        rig.LastEmitted["A"] = t - 10 * Minute;
        rig.LastEmitted["B"] = t - 10 * Day;
        rig.LastEmitted["C"] = t - 5 * Minute;
        rig.OtHolds(1.0);
        return (rig, t);
    }

    [Fact]
    public async Task Only_loops_delivering_at_the_start_and_without_a_dismissed_gap_are_loaded()
    {
        var (rig, t) = Rig();
        rig.Add("C", t - 2 * Hour, t + 30 * Minute, GapStates.Dismissed);   // the owner dismissed C's gap
        rig.Add(null, t, t + Hour);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().ContainSingle().Which.LoopIds.Should().Equal("A");
    }

    [Fact]
    public async Task A_loop_with_an_open_per_loop_gap_covering_the_start_is_left_out()
    {
        var (rig, t) = Rig();
        rig.Add("C", t - 20 * Minute, null, GapStates.Open);   // still open: no end
        rig.Add(null, t, t + Hour);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().ContainSingle().Which.LoopIds.Should().Equal("A");
    }

    [Fact]
    public void Last_emitted_exactly_one_hour_before_the_start_counts_one_millisecond_more_does_not()
    {
        const long t = 1_800_000_000_000;
        var last = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["EDGE"] = t - WholeSourceLoops.DeliveringWithinMs, ["LATE"] = t - WholeSourceLoops.DeliveringWithinMs - 1,
            ["NOW"] = t + 5 * Minute,
        };

        WholeSourceLoops.DeliveringWithinMs.Should().Be(Hour);
        WholeSourceLoops.Delivering(t, last, Array.Empty<DataGap>()).Should().BeEquivalentTo(new[] { "EDGE", "NOW" });
    }

    [Fact]
    public void Per_loop_gaps_exclude_only_when_open_or_dismissed_and_covering_the_start()
    {
        const long t = 1_800_000_000_000;
        var last = new[] { "P", "Q", "R", "S", "U" }.ToDictionary(l => l, _ => t, StringComparer.OrdinalIgnoreCase);
        DataGap Row(string loop, long start, long? end, string state) => new()
        {
            GapId = Guid.NewGuid(), DataSourceId = Live, LoopId = loop, StartMs = start, EndMs = end, State = state,
        };
        var rows = new[]
        {
            Row("P", t - Hour, t + Hour, GapStates.Waiting),     // covers the start, but neither open nor dismissed
            Row("Q", t + Minute, null, GapStates.Open),          // starts after the start
            Row("R", t - Hour, t, GapStates.Dismissed),          // ended at the start
            Row("S", t, null, GapStates.Open),                   // covers the start
            Row("U", t - Hour, t + 1, GapStates.Dismissed),      // covers the start
        };

        WholeSourceLoops.Delivering(t, last, rows).Should().BeEquivalentTo(new[] { "P", "Q", "R" });
    }

    [Fact]
    public async Task A_grouped_run_loads_the_per_loop_gaps_loops_plus_only_the_qualifying_loops()
    {
        var (rig, t) = Rig("A", "B", "C", "S");
        rig.LastEmitted["S"] = t - 10 * Day;
        rig.Add("B", t + 30 * Minute, t + 90 * Minute, GapStates.Closed);   // B's own gap, overlapping
        rig.Add(null, t, t + Hour);

        await rig.CheckAsync();

        var run = rig.Runs.Rows.Should().ContainSingle("the gaps overlap: one run").Subject;
        run.LoopIds.Should().Equal("A", "B", "C");
        (run.FromMs, run.ToMs).Should().Be((t, t + 90 * Minute));
    }

    [Fact]
    public async Task Retry_of_a_whole_source_gap_uses_the_same_scope()
    {
        var (rig, t) = Rig();
        rig.Add("C", t - 2 * Hour, t + 30 * Minute, GapStates.Dismissed);
        var gap = rig.Add(null, t, t + Hour, GapStates.NotOnOt);
        var api = new GapApi(rig.Gaps, rig.Runs, rig.Registry, new OtCatalog(rig.OtSources), rig.FeedState, rig.Clock,
            new BackfillOptions(), new AutoBackfillOptions(), new FakeAudit());

        var result = await api.RetryAsync(gap.GapId, "alice", default);

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(202);
        rig.Runs.Rows.Should().ContainSingle().Which.LoopIds.Should().Equal("A");
    }

    [Fact]
    public async Task The_historian_check_makes_no_whole_source_row_from_loops_silent_before_the_hour()
    {
        // B and C stop at hour 10 and stay silent; A misses hour 40 only. Before CHG-253 all three missed hour 40, so it
        // became a whole-source row that stood for B and C too.
        var rig = new HistorianReconcilerTests.ReconcileRig("A", "B", "C");
        var to = new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var from = to - 72 * Hour;
        rig.Hist.Count = (loop, h) => loop == "A" ? (h == from + 40 * Hour ? 0 : 720) : h < from + 10 * Hour ? 720 : 0;
        rig.LastEmitted["B"] = rig.LastEmitted["C"] = from + 10 * Hour - 5_000;

        await rig.RunAsync();

        rig.Gaps.Rows.Should().NotContain(r => r.LoopId == null);
        rig.Gaps.Rows.Should().ContainSingle(r => r.LoopId == "A")
            .Which.Should().BeEquivalentTo(new { StartMs = from + 40 * Hour, EndMs = (long?)(from + 41 * Hour) });
    }

    [Fact]
    public void The_manual_All_loops_still_means_every_active_loop()
    {
        var registry = new[] { Bf.Loop("A"), Bf.Loop("B", active: false), Bf.Loop("C") };

        AutoBackfillRules.ActiveLoops(registry, new HashSet<string>()).Should().Equal("A", "C");
    }

    private sealed class OtCatalog(List<Guid> ids) : IOtSourceCatalog
    {
        public Task<IReadOnlyList<Guid>> ActiveOtSourcesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>(ids.ToList());
    }
}
