using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill.Gaps;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.GapRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>
/// CHG-236 Task 1.2f: an open source-wide gap whose recovery stalls (some members back, the share never reached) ends
/// Gaps:SourceWideStallMinutes after the last recovery; the silent members then get their own gaps from its start.
/// </summary>
public class GapDetectorStallTests
{
    /// <summary>All loops sending, then all silent until the source-wide row is open. Returns its start.</summary>
    private static async Task<long> OpenSourceWide(GapRig rig, string[] loops)
    {
        rig.Live(loops);
        var start = rig.Now - 200;
        await rig.RunUntil(rig.Now + 11 * Minute);
        rig.Single().Should().BeEquivalentTo(new { LoopId = (string?)null, StartMs = start, EndMs = (long?)null });
        return start;
    }

    /// <summary>One loop after another sends one new sample, a minute apart. Returns the last one's event time.</summary>
    private static async Task<long> Recover(GapRig rig, params string[] loops)
    {
        long last = 0;
        foreach (var loop in loops)
        {
            await rig.RunUntil(rig.Now + Minute);
            rig.Live(loop);
            last = rig.Now - 200;
        }
        return last;
    }

    [Fact]
    public async Task Stalled_recovery_ends_the_row_at_the_last_recovery_and_the_silent_members_get_own_gaps()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        var start = await OpenSourceWide(rig, loops);
        var last = await Recover(rig, loops[0], loops[1], loops[2]);

        await rig.RunUntil(rig.Now + 29 * Minute, loops[..3]);
        rig.Store.Rows.Should().ContainSingle("29 minutes after the last recovery is not a stall yet");

        await rig.RunUntil(rig.Now + 2 * Minute, loops[..3]);

        rig.Store.Rows.Should().HaveCount(8);
        rig.Store.Rows.Single(g => g.LoopId is null).Should().BeEquivalentTo(new
            { StartMs = start, EndMs = (long?)last, State = GapStates.Closed });
        var own = rig.Store.Rows.Where(g => g.LoopId is not null).ToList();
        own.Select(g => g.LoopId).Should().BeEquivalentTo(loops[3..]);
        own.Should().OnlyContain(g => g.StartMs == start && g.EndMs == null && g.State == GapStates.Open);
    }

    [Fact]
    public async Task The_stall_end_logs_one_warning_with_the_counts()
    {
        var loops = Loops(10);
        var logs = new CapturingLoggerFactory();
        var rig = new GapRig(new GapOptions(), logs, loops);
        await OpenSourceWide(rig, loops);
        await Recover(rig, loops[0], loops[1], loops[2]);

        await rig.RunUntil(rig.Now + 31 * Minute, loops[..3]);

        var line = logs.At(LogLevel.Warning, "stalled").Should().ContainSingle().Subject;
        line.Should().Contain("3 of 10").And.Contain("9 needed").And.Contain("7 still silent").And.Contain("30 min");
    }

    [Fact]
    public async Task Recoveries_less_than_30_min_apart_keep_the_row_open_until_the_share_is_back()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        var start = await OpenSourceWide(rig, loops);
        for (var i = 0; i < 8; i++)
        {
            await rig.RunUntil(rig.Now + 20 * Minute, loops[..i]);
            rig.Live(loops[i]);
        }
        await rig.RunUntil(rig.Now + 20 * Minute, loops[..8]);
        rig.Single().EndMs.Should().BeNull("a recovery came every 20 minutes");

        rig.Live(loops[8]);
        var last = rig.Now - 200;
        await rig.RunUntil(rig.Now + Minute, loops[..9]);

        rig.Store.Rows.Single(g => g.LoopId is null).Should().BeEquivalentTo(new { StartMs = start, EndMs = (long?)last });
        rig.Store.Rows.Where(g => g.LoopId is not null).Select(g => g.LoopId).Should().BeEquivalentTo(new[] { loops[9] });
    }

    [Fact]
    public async Task A_row_with_nobody_back_stays_open_for_hours()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        await OpenSourceWide(rig, loops);

        await rig.RunUntil(rig.Now + 6 * 60 * Minute);

        rig.Single().Should().BeEquivalentTo(new { LoopId = (string?)null, EndMs = (long?)null });
    }

    [Fact]
    public async Task Stall_minutes_0_turns_the_stall_end_off()
    {
        var loops = Loops(10);
        var rig = new GapRig(new GapOptions(SourceWideStallMinutes: 0), loops);
        await OpenSourceWide(rig, loops);
        await Recover(rig, loops[0], loops[1], loops[2]);

        await rig.RunUntil(rig.Now + 5 * 60 * Minute, loops[..3]);

        rig.Single().Should().BeEquivalentTo(new { LoopId = (string?)null, EndMs = (long?)null });
    }

    [Fact]
    public async Task An_adopted_row_stalls_30_min_after_the_last_flowing_loop_and_the_loops_later_open_their_own_gaps()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        var start = rig.Now - 3 * 24 * 60 * Minute;
        rig.Store.Rows.Add(new DataGap { GapId = Guid.NewGuid(), DataSourceId = Source, LoopId = null, StartMs = start,
            Origin = GapOrigins.Startup, State = GapStates.Open });
        foreach (var loop in loops) rig.Detector.Seed(loop, start);
        await rig.Detector.AdoptOpenAsync(default);

        // Three loops flow again after the restart; the clock starts at the first recovery, not at the old open time.
        await rig.RunUntil(rig.Now + 2 * Minute);
        rig.Live(loops[..3]);
        var last = rig.Now - 200;
        await rig.RunUntil(rig.Now + 29 * Minute, loops[..3]);
        rig.Store.Rows.Should().ContainSingle(g => g.LoopId == null && g.EndMs == null);

        await rig.RunUntil(rig.Now + 2 * Minute, loops[..3]);
        rig.Store.Rows.Single(g => g.LoopId is null).EndMs.Should().Be(last);
        rig.Store.Rows.Where(g => g.LoopId is not null).Select(g => g.LoopId).Should().BeEquivalentTo(loops[3..]);

        // The flowing loops go silent one after the other, 8 min apart (not together: three together would be a new
        // source-wide row of their own, see the merge test): each opens its own gap.
        await rig.RunUntil(rig.Now + 8 * Minute, loops[..3]);
        await rig.RunUntil(rig.Now + 8 * Minute, loops[1..3]);
        await rig.RunUntil(rig.Now + 8 * Minute, loops[2..3]);
        await rig.RunUntil(rig.Now + 12 * Minute);
        rig.Store.Rows.Where(g => g.LoopId is not null && g.EndMs == null).Select(g => g.LoopId)
            .Should().BeEquivalentTo(loops, "the three loops open their own gaps now that the row no longer covers them");
    }

    [Fact]
    public async Task Snapshot_shows_the_open_row_and_nothing_after_it_ends()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        rig.Detector.SourceWideSnapshot().Should().BeNull();
        var start = await OpenSourceWide(rig, loops);

        rig.Detector.SourceWideSnapshot()!.Should().BeEquivalentTo(new
        {
            Source = "gap-test", Members = 10, Recovered = 0, Needed = 9,
            Start = DateTimeOffset.FromUnixTimeMilliseconds(start), LastRecoveryAt = (DateTimeOffset?)null,
            MinutesUntilStall = (double?)null,
        });

        await Recover(rig, loops[0], loops[1], loops[2]);
        var lastAt = DateTimeOffset.FromUnixTimeMilliseconds(rig.Now);
        await rig.RunUntil(rig.Now + 10 * Minute, loops[..3]);

        var s = rig.Detector.SourceWideSnapshot()!;
        s.Recovered.Should().Be(3);
        s.LastRecoveryAt.Should().Be(lastAt);
        s.MinutesUntilStall.Should().BeApproximately(20, 0.2);

        await rig.RunUntil(rig.Now + 21 * Minute, loops[..3]);
        rig.Detector.SourceWideSnapshot().Should().BeNull();
    }

    /// <summary>Opens the row with all <paramref name="count"/> loops silent, recovers the first <paramref name="flowing"/>,
    /// lets the stall end it, then runs 3 hours more with those loops flowing. Returns the rig, the row's start and the
    /// number of register writes right after the stall end.</summary>
    private static async Task<(GapRig Rig, string[] Loops, long Start, int Batches)> StallThenSettle(int count, int flowing)
    {
        var loops = Loops(count);
        var rig = new GapRig(loops);
        var start = await OpenSourceWide(rig, loops);
        await Recover(rig, loops[..flowing]);
        await rig.RunUntil(rig.Now + 31 * Minute, loops[..flowing]);
        rig.Store.Rows.Where(g => g.LoopId is not null).Should().HaveCount(count - flowing, "the stall ended the row");
        var batches = rig.Store.Batches;
        await rig.RunUntil(rig.Now + 3 * 60 * Minute, loops[..flowing]);
        return (rig, loops, start, batches);
    }

    [Theory]
    [InlineData(10, 1)]    // 9 silent of 10 is enough for a new source-wide row if the split gaps were counted
    [InlineData(240, 11)]  // the lab case
    public async Task Gaps_made_at_a_stall_end_are_never_merged_into_a_new_source_wide_row(int count, int flowing)
    {
        var (rig, loops, start, batches) = await StallThenSettle(count, flowing);

        rig.Store.Batches.Should().Be(batches, "no row is deleted or inserted in 3 hours of sweeps");
        rig.Store.Rows.Where(g => g.LoopId is null).Should().ContainSingle().Which.EndMs.Should().NotBeNull();
        var own = rig.Store.Rows.Where(g => g.LoopId is not null).ToList();
        own.Select(g => g.LoopId).Should().BeEquivalentTo(loops[flowing..]);
        own.Should().OnlyContain(g => g.StartMs == start && g.EndMs == null && g.State == GapStates.Open);
    }

    [Fact]
    public async Task Loops_without_split_gaps_still_merge_among_themselves_when_they_go_silent_together()
    {
        // 12 registered loops; two of them have never sent, so they have no track and no split gap.
        var all = Loops(12);
        var rig = new GapRig(all);
        var start = await OpenSourceWide(rig, all[..10]);
        await Recover(rig, all[0]);
        await rig.RunUntil(rig.Now + 31 * Minute, all[0]);
        rig.Store.Rows.Where(g => g.LoopId is not null).Should().HaveCount(9);

        rig.Live(all[0], all[10], all[11]);               // the recovered loop and two fresh ones, then all silent
        await rig.RunUntil(rig.Now + 11 * Minute);

        // The three are 3 of 3 active loops without a split gap (share 0.9, MinLoopsForSourceWide 2): one new row.
        var open = rig.Store.Rows.Where(g => g.EndMs == null).ToList();
        open.Where(g => g.LoopId is null).Should().ContainSingle();
        var own = open.Where(g => g.LoopId is not null).ToList();
        own.Select(g => g.LoopId).Should().BeEquivalentTo(all[1..10], "the nine split gaps are untouched");
        own.Should().OnlyContain(g => g.StartMs == start);
    }

    [Fact]
    public async Task A_row_made_by_a_merge_never_stall_ends_for_loops_that_never_stopped()
    {
        var loops = Loops(10);
        var rig = new GapRig(new GapOptions(SourceWideShare: 0.8), loops);
        rig.Live(loops);
        await rig.RunUntil(rig.Now + 11 * Minute, loops[..2]);   // 8 of 10 silent: 0.8 of the source, 2 never stopped
        rig.Single().LoopId.Should().BeNull();

        await rig.RunUntil(rig.Now + 2 * 60 * Minute, loops[..2]);

        rig.Single().Should().BeEquivalentTo(new { LoopId = (string?)null, EndMs = (long?)null });
    }

    [Fact]
    public async Task A_retired_loops_recovery_neither_arms_the_clock_nor_sets_the_end_time()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        await OpenSourceWide(rig, loops);
        await Recover(rig, loops[0]);
        await rig.RunUntil(rig.Now + Minute, loops[..1]);
        rig.Live(loops[1]);
        var second = rig.Now - 200;
        await rig.RunUntil(rig.Now + Minute, loops[..2]);
        rig.Live(loops[2]);                                       // the newest recovery
        await rig.Retire(loops[2]);

        await rig.RunUntil(rig.Now + 31 * Minute, loops[..2]);

        rig.Store.Rows.Single(g => g.LoopId is null).EndMs.Should().Be(second);
        rig.Store.Rows.Where(g => g.LoopId is not null).Select(g => g.LoopId).Should().BeEquivalentTo(loops[3..]);
    }

    /// <summary>A restart: a new detector over the same register and registry, seeded as loop_state would, then adopting.</summary>
    private static async Task<GapDetector> Restart(GapRig rig, string[] loops)
    {
        var d = new GapDetectorFactory(rig.Store, new GapOptions(), NullLoggerFactory.Instance, () => rig.Now)
            .Create(Source, "gap-test", rig.Registry)!;
        foreach (var loop in loops) d.Seed(loop, rig.Now - Minute);
        await d.AdoptOpenAsync(default);
        return d;
    }

    private static async Task Run(GapRig rig, GapDetector d, long to, params string[] alive)
    {
        while (rig.Now < to)
        {
            rig.Now = Math.Min(to, rig.Now + 10_000);
            foreach (var loop in alive) d.OnSample(loop, rig.Now - 200);
            d.Sweep(rig.Now);
        }
        (await d.FlushAsync()).Should().BeTrue();
    }

    [Theory]
    [InlineData(10, 1)]
    [InlineData(240, 11)]
    public async Task After_a_restart_the_adopted_split_gaps_are_not_merged_and_the_flowing_loops_open_their_own_gaps(
        int count, int flowing)
    {
        var (rig, loops, start, _) = await StallThenSettle(count, flowing);
        var rowsBefore = rig.Store.Rows.ToList();
        var d = await Restart(rig, loops);
        var batches = rig.Store.Batches;

        await Run(rig, d, rig.Now + 3 * 60 * Minute, loops[..flowing]);

        rig.Store.Batches.Should().Be(batches, "no row is deleted or inserted after the restart");
        rig.Store.Rows.Should().BeEquivalentTo(rowsBefore);
        // The flowing loops are cut one after the other, 6 min apart (together they would be a new row of their own).
        for (var i = 0; i < flowing; i++) await Run(rig, d, rig.Now + 6 * Minute, loops[i..flowing]);
        await Run(rig, d, rig.Now + 12 * Minute);

        rig.Store.Rows.Where(g => g.LoopId is null && g.EndMs == null).Should().BeEmpty();
        rig.Store.Rows.Where(g => g.LoopId is not null && g.EndMs == null).Select(g => g.LoopId)
            .Should().BeEquivalentTo(loops, "the flowing loops open their own gaps beside the adopted ones");
        rig.Store.Rows.Where(g => g.LoopId is not null && g.StartMs == start).Should().HaveCount(count - flowing);
    }

    [Fact]
    public async Task After_a_restart_only_the_loops_without_an_adopted_gap_merge_among_themselves()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        var start = rig.Now - 5 * 60 * Minute;
        foreach (var loop in loops[..5])
            rig.Store.Rows.Add(new DataGap { GapId = Guid.NewGuid(), DataSourceId = Source, LoopId = loop, StartMs = start });
        var d = await Restart(rig, loops);

        await Run(rig, d, rig.Now + 5 * Minute, loops[5..]);
        await Run(rig, d, rig.Now + 11 * Minute);   // the five fresh loops go silent together

        // 5 of 5 loops without an adopted gap are silent (share 0.9 of THOSE, not of 10): one source-wide row;
        // the five adopted rows stay as they were.
        rig.Store.Rows.Where(g => g.LoopId is null && g.EndMs == null).Should().ContainSingle();
        rig.Store.Rows.Where(g => g.LoopId is not null).Select(g => g.LoopId).Should().BeEquivalentTo(loops[..5]);
        rig.Store.Rows.Where(g => g.LoopId is not null).Should().OnlyContain(g => g.StartMs == start && g.EndMs == null);
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData("0", 0)]
    [InlineData("45", 45)]
    [InlineData("junk", 30)]
    public void Stall_minutes_setting_defaults_to_30_parses_invariantly_and_0_means_off(string? value, int expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Gaps:SourceWideStallMinutes"] = value }).Build();
        GapOptions.From(config).SourceWideStallMinutes.Should().Be(expected);
    }
}
