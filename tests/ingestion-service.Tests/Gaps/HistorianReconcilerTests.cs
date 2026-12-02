using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236 Task 5.3: the daily historian check. Now is 10:30 UTC, so the checked hours end at 08:00 (the last two
/// hours are left out) and start 72 h earlier.</summary>
public class HistorianReconcilerTests
{
    private const long Hour = 3_600_000;
    private static readonly Guid Src = GapRig.Source;
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 30, 0, TimeSpan.Zero);
    private static readonly long To = new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly long From = To - 72 * Hour;

    [Fact]
    public async Task Hours_below_95_percent_become_gap_rows()
    {
        var rig = new ReconcileRig("A", "B", "C");
        rig.Hist.Count = (loop, h) => loop == "A" && h == From + 10 * Hour ? 683 : loop == "B" && h == From + 20 * Hour ? 684 : 720;
        await rig.RunAsync();
        var row = rig.Gaps.Rows.Should().ContainSingle().Subject;
        row.LoopId.Should().Be("A");
        row.StartMs.Should().Be(From + 10 * Hour);
        row.EndMs.Should().Be(From + 11 * Hour);
        row.Origin.Should().Be(GapOrigins.Reconcile);
        row.State.Should().Be(GapStates.Closed);
        row.DataSourceId.Should().Be(Src);
    }

    [Fact]
    public async Task A_loop_that_never_reaches_the_grid_is_stored_on_change_and_not_checked()
    {
        // Final review (5.3 #3): B's PV changes slowly, so the joiner emits about 300 samples an hour, never 720. It is not
        // reported missing every hour, every day; A still is when it drops an hour.
        var rig = new ReconcileRig("A", "B", "C");
        rig.Hist.Count = (loop, h) => loop == "B" ? 250 + (int)(h / Hour % 100) : loop == "A" && h == From + 10 * Hour ? 0 : 720;

        await rig.RunAsync();

        rig.Gaps.Rows.Should().ContainSingle().Which.LoopId.Should().Be("A");
        ReconcileRules.NeverFull(new Dictionary<long, int> { [0] = 300, [Hour] = 683 }, 720).Should().BeTrue();
        ReconcileRules.NeverFull(new Dictionary<long, int> { [0] = 0, [Hour] = 684 }, 720).Should().BeFalse("684 is 95 %");
    }

    [Fact]
    public async Task Hours_covered_by_existing_gap_are_skipped()
    {
        var rig = new ReconcileRig("A", "B", "C");
        rig.Hist.Count = (loop, h) => loop == "A" && (h == From + 10 * Hour || h == From + 30 * Hour) ? 0 : 720;
        // any state, and a row that merely overlaps the hour covers it
        rig.Gaps.Rows.Add(new DataGap
        {
            GapId = Guid.NewGuid(), DataSourceId = Src, LoopId = "A", StartMs = From + 10 * Hour - 60_000,
            EndMs = From + 10 * Hour + 60_000, State = GapStates.Dismissed, Origin = GapOrigins.Live,
        });
        await rig.RunAsync();
        rig.Gaps.Rows.Where(r => r.Origin == GapOrigins.Reconcile).Should().ContainSingle()
            .Which.StartMs.Should().Be(From + 30 * Hour);
    }

    [Fact]
    public async Task Adjacent_hours_join_into_one_gap()
    {
        var rig = new ReconcileRig("A", "B", "C");
        rig.Hist.Count = (loop, h) =>
            loop == "A" && ((h >= From + 5 * Hour && h < From + 8 * Hour) || h == From + 9 * Hour) ? 100 : 720;
        await rig.RunAsync();
        rig.Gaps.Rows.OrderBy(r => r.StartMs).Select(r => (r.StartMs, r.EndMs)).Should().Equal(
            (From + 5 * Hour, (long?)(From + 8 * Hour)), (From + 9 * Hour, (long?)(From + 10 * Hour)));
    }

    [Fact]
    public async Task Last_two_hours_are_not_checked()
    {
        var rig = new ReconcileRig("A", "B");
        rig.Hist.Count = (loop, h) => loop == "A" && h >= To - 3 * Hour ? 0 : 720;
        await rig.RunAsync();
        rig.Hist.Queries.Should().OnlyContain(q => q.To == To && q.From == From);
        rig.Gaps.Rows.Should().ContainSingle().Which.EndMs.Should().Be(To);
    }

    [Fact]
    public async Task Plant_wide_hour_becomes_one_source_wide_row()
    {
        var rig = new ReconcileRig(ReconcileRig.Loops(10));
        rig.Hist.Count = (loop, h) => h == From + 4 * Hour && loop != "FIC001" ? 0 : 720;
        await rig.RunAsync();
        var row = rig.Gaps.Rows.Should().ContainSingle().Subject;
        row.LoopId.Should().BeNull();
        row.StartMs.Should().Be(From + 4 * Hour);
        row.EndMs.Should().Be(From + 5 * Hour);
    }

    [Fact]
    public async Task Eight_of_ten_loops_missing_stay_per_loop()
    {
        var rig = new ReconcileRig(ReconcileRig.Loops(10));
        rig.Hist.Count = (loop, h) => h == From + 4 * Hour && string.CompareOrdinal(loop, "FIC009") < 0 ? 0 : 720;
        await rig.RunAsync();
        rig.Gaps.Rows.Should().HaveCount(8).And.OnlyContain(r => r.LoopId != null);
    }

    [Fact]
    public async Task One_count_query_per_loop_and_a_second_run_adds_nothing()
    {
        var rig = new ReconcileRig("A", "B", "C");
        rig.Hist.Count = (loop, h) => loop == "B" && h == From + 7 * Hour ? 0 : 720;
        await rig.RunAsync();
        rig.Hist.Queries.Should().HaveCount(3);
        await rig.RunAsync();
        rig.Gaps.Rows.Should().ContainSingle();
    }

    [Fact]
    public async Task A_loop_the_historian_cannot_read_is_skipped_not_reported()
    {
        var rig = new ReconcileRig("A", "B");
        rig.Hist.Fail = loop => loop == "A";
        rig.Hist.Count = (_, _) => 0;
        await rig.RunAsync();
        rig.Gaps.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Retired_loops_and_never_written_loops_are_not_checked()
    {
        var rig = new ReconcileRig("A", "B", "C");
        rig.Registry.Loops[0] = Bf.Loop("A", active: false);
        rig.Hist.Count = (_, _) => 0;
        await rig.RunAsync();
        rig.Gaps.Rows.Should().BeEmpty();
        rig.Hist.Queries.Select(q => q.Loop).Should().NotContain("A");
    }

    [Fact]
    public async Task Hours_before_a_loops_first_data_are_not_gaps()
    {
        var rig = new ReconcileRig("A", "B", "C");
        rig.Hist.Count = (loop, h) => loop == "A" && h < From + 6 * Hour ? 0 : 720;
        await rig.RunAsync();
        rig.Gaps.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task First_partial_hour_of_a_new_loop_is_not_a_gap()
    {
        var rig = new ReconcileRig("A", "B", "C");
        rig.Hist.Count = (loop, h) => loop == "A" ? (h < From + 6 * Hour ? 0 : h == From + 6 * Hour ? 360 : 720) : 720;
        await rig.RunAsync();
        rig.Gaps.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task A_gap_ending_exactly_on_an_hour_boundary_does_not_cover_that_hour()
    {
        var rig = new ReconcileRig("A", "B", "C");
        rig.Hist.Count = (loop, h) => loop == "A" && (h == From + 10 * Hour || h == From + 11 * Hour) ? 0 : 720;
        rig.Gaps.Rows.Add(new DataGap
        {
            GapId = Guid.NewGuid(), DataSourceId = Src, LoopId = "A", StartMs = From + 9 * Hour,
            EndMs = From + 11 * Hour, State = GapStates.Closed, Origin = GapOrigins.Live,
        });
        await rig.RunAsync();
        rig.Gaps.Rows.Where(r => r.Origin == GapOrigins.Reconcile).Should().ContainSingle()
            .Which.StartMs.Should().Be(From + 11 * Hour);
    }

    [Fact]
    public async Task One_failing_source_does_not_stop_the_others()
    {
        var other = Guid.Parse("cccccccc-0000-0000-0000-000000000236");
        var rig = new ReconcileRig("A", "B") { ExtraSource = other, FailSource = Src };
        rig.Hist.Count = (loop, h) => loop == "A" && h == From + 7 * Hour ? 0 : 720;
        await rig.RunAsync();
        rig.Gaps.Rows.Should().ContainSingle().Which.DataSourceId.Should().Be(other);
    }

    [Fact]
    public async Task Gaps_enabled_false_runs_nothing()
    {
        var rig = new ReconcileRig("A") { Enabled = false };
        rig.Hist.Count = (_, _) => 0;
        var reconciler = rig.Reconciler();
        await reconciler.StartAsync(default);
        await reconciler.StopAsync(default);
        rig.Hist.Queries.Should().BeEmpty();
        rig.Clock.Delays.Should().Be(0);
    }

    [Theory]
    [InlineData(10, 30, 14.5)]
    [InlineData(0, 30, 0.5)]
    [InlineData(1, 0, 24)]
    public void Next_run_is_the_next_time_of_day(int h, int m, double hoursUntil)
    {
        var now = new DateTimeOffset(2026, 11, 28, h, m, 0, TimeSpan.Zero);
        HistorianReconciler.UntilNext(now, TimeSpan.FromHours(1)).TotalHours.Should().BeApproximately(hoursUntil, 1e-6);
    }

    [Fact]
    public void Options_read_the_schedule_and_fall_back()
    {
        var c = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Gaps:ReconcileAtUtc"] = "03:15", ["Gaps:ReconcileDays"] = "5" }).Build();
        ReconcileOptions.From(c).Should().Be(new ReconcileOptions(new TimeSpan(3, 15, 0), 5));
        var bad = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Gaps:ReconcileAtUtc"] = "x", ["Gaps:ReconcileDays"] = "0" }).Build();
        ReconcileOptions.From(bad).Should().Be(new ReconcileOptions(new TimeSpan(1, 0, 0), 3));
    }

    internal sealed class ReconcileRig
    {
        public readonly FakeGapStore Gaps = new();
        public readonly CountingHistorian Hist = new();
        public readonly FakeRegistry Registry = new();
        public readonly FakeRunClock Clock = new() { UtcNow = Now };
        public bool Enabled = true;
        public Guid? ExtraSource;
        public Guid? FailSource;
        /// <summary>CHG-253: loop_state.last_emitted_ts_ms per loop; a loop not listed was delivering at Now.</summary>
        public readonly Dictionary<string, long> LastEmitted = new(StringComparer.OrdinalIgnoreCase);
        private readonly string[] _loops;

        public ReconcileRig(params string[] loops)
        {
            _loops = loops;
            foreach (var l in loops) Registry.Loops.Add(Bf.Loop(l));
        }

        public static string[] Loops(int n) => GapRig.Loops(n);

        public HistorianReconciler Reconciler() => new(Gaps, Hist, new Sources(ExtraSource), new Catalog(_loops, FailSource, LastEmitted), Registry, Clock,
            new ReconcileOptions(TimeSpan.FromHours(1), 3), new GapOptions(Enabled: Enabled),
            NullLogger<HistorianReconciler>.Instance);

        public Task RunAsync() => Reconciler().RunOnceAsync(default);

        private sealed class Sources(Guid? extra) : IReconcileSources
        {
            public Task<IReadOnlyList<ReconcileSource>> ActiveAsync(CancellationToken ct)
            {
                var list = new List<ReconcileSource> { new(Src, 5) };
                if (extra is { } e) list.Add(new ReconcileSource(e, 5));
                return Task.FromResult<IReadOnlyList<ReconcileSource>>(list);
            }
        }

        private sealed class Catalog(string[] loops, Guid? failing, Dictionary<string, long> lastEmitted) : ILoopFeedState
        {
            public Task<IReadOnlyDictionary<string, long>> LastEmittedAsync(Guid liveSourceId, CancellationToken ct) =>
                liveSourceId == failing ? throw new InvalidOperationException("catalog down")
                    : Task.FromResult<IReadOnlyDictionary<string, long>>(loops.ToDictionary(l => l,
                        l => lastEmitted.TryGetValue(l, out var ts) ? ts : Now.ToUnixTimeMilliseconds(),
                        StringComparer.OrdinalIgnoreCase));
        }
    }

    internal sealed class CountingHistorian : IHistorianPresence
    {
        public Func<string, long, int> Count = (_, _) => 720;
        public Func<string, bool> Fail = _ => false;
        public readonly List<(string Loop, long From, long To)> Queries = new();

        public Task<IReadOnlyDictionary<long, int>> CountPerHourAsync(string loopId, long fromMs, long toMs, CancellationToken ct)
        {
            Queries.Add((loopId, fromMs, toMs));
            if (Fail(loopId)) throw new HttpRequestException("historian down");
            var d = new Dictionary<long, int>();
            for (var h = fromMs; h < toMs; h += Hour) d[h] = Count(loopId, h);
            return Task.FromResult<IReadOnlyDictionary<long, int>>(d);
        }

        /// <summary>CHG-241: the check reads slots held; Count(loop, hour) slots of the hour hold one row (720 = every 5 s slot).</summary>
        public async Task<IReadOnlyDictionary<long, int>> SlotCountsAsync(string loopId, long fromMs, long toMs, int gridSeconds,
            CancellationToken ct)
        {
            var perHour = await CountPerHourAsync(loopId, fromMs, toMs, ct);
            var g = gridSeconds * 1000L;
            return perHour.SelectMany(h => Enumerable.Range(0, h.Value).Select(k => h.Key + k * g)).ToDictionary(s => s, _ => 1);
        }

        public Task<IReadOnlySet<long>> TimestampsAsync(string loopId, long fromMs, long toMs, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<OtParameterPoint>> LastRowBeforeAsync(string loopId, long beforeMs, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
