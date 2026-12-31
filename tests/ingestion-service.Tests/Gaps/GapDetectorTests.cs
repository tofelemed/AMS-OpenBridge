using FluentAssertions;
using Microsoft.Extensions.Logging;
using Traverse.IngestionService.Backfill.Gaps;
using Xunit;
using static Traverse.Tests.IngestionService.Gaps.GapRig;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>
/// CHG-236 Task 5.1: the live gap detector of one data source, over a fake register and a fake wall clock. Silence is
/// measured on the wall clock since the loop's last accepted live sample; a gap starts at that sample's event time and
/// ends at the first later live sample's event time.
/// </summary>
public class GapDetectorTests
{
    [Fact]
    public async Task Silence_longer_than_10_min_opens_gap_at_last_sample_time()
    {
        var rig = new GapRig("FIC101", "FIC102");
        rig.Live("FIC101", "FIC102");
        var lastSample = rig.Now - 200;

        await rig.RunUntil(rig.Now + 10 * Minute - 10_000, "FIC102");
        rig.Store.Rows.Should().BeEmpty("9 min 50 s of silence is not a gap yet");

        await rig.RunUntil(rig.Now + 10_000, "FIC102");

        rig.Single().Should().BeEquivalentTo(new
        {
            DataSourceId = Source, LoopId = "FIC101", StartMs = lastSample, EndMs = (long?)null,
            State = GapStates.Open, Origin = GapOrigins.Live,
        });
    }

    [Fact]
    public async Task Samples_lost_before_Kafka_are_one_closed_gap_of_the_whole_source()
    {
        var rig = new GapRig("FIC101", "FIC102");
        rig.Live("FIC101", "FIC102");
        var from = rig.Now - 25 * Minute;

        rig.Detector.RecordLost(from, from + 10 * Minute - 1);   // shorter than a gap
        rig.Detector.RecordLost(from, from + 20 * Minute);
        await rig.RunUntil(rig.Now + Minute, "FIC101", "FIC102");

        rig.Single().Should().BeEquivalentTo(new
        {
            DataSourceId = Source, LoopId = (string?)null, StartMs = from, EndMs = (long?)(from + 20 * Minute),
            State = GapStates.Closed, Origin = GapOrigins.Live,
        });
    }

    [Fact]
    public async Task First_sample_after_silence_closes_gap()
    {
        var rig = new GapRig("FIC101", "FIC102");
        rig.Live("FIC101", "FIC102");
        var start = rig.Now - 200;
        await rig.RunUntil(rig.Now + 25 * Minute, "FIC102");

        rig.Detector.OnSample("FIC101", start - Minute);   // a retained replay of an older value
        rig.Detector.OnSample("FIC101", start);            // the last value once more
        await rig.RunUntil(rig.Now + 10_000, "FIC102");
        rig.Single().State.Should().Be(GapStates.Open, "neither sample is later than the gap's start");

        rig.Live("FIC101");
        var end = rig.Now - 200;
        await rig.RunUntil(rig.Now + 5 * Minute, "FIC101", "FIC102");

        rig.Single().Should().BeEquivalentTo(new
        {
            LoopId = "FIC101", StartMs = start, EndMs = (long?)end, State = GapStates.Closed, Origin = GapOrigins.Live,
        });
    }

    [Fact]
    public async Task Gap_shorter_than_10_min_is_discarded()
    {
        // The wall clock saw 11 minutes of silence, but the gateway's buffered sample shows data 6 minutes after the start.
        var rig = new GapRig("FIC101", "FIC102");
        rig.Live("FIC101", "FIC102");
        var start = rig.Now - 200;
        await rig.RunUntil(rig.Now + 11 * Minute, "FIC102");
        rig.Single().State.Should().Be(GapStates.Open);

        rig.Detector.OnSample("FIC101", start + 6 * Minute);
        await rig.RunUntil(rig.Now + 10_000, "FIC102");

        rig.Store.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Most_loops_silent_together_give_one_source_wide_gap()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        var start = rig.Now - 200;
        rig.Live(loops);
        for (var quiet = 1; quiet <= 8; quiet++)            // FIC001..FIC009 go quiet 15 s apart; FIC010 keeps sending
            await rig.RunUntil(rig.Now + 15_000, loops[quiet..]);
        await rig.RunUntil(rig.Now + 9 * Minute, "FIC010");
        rig.Store.Rows.Should().HaveCountGreaterThan(1).And.OnlyContain(g => g.LoopId != null,
            "fewer than 9 of the 10 loops are silent so far");

        await rig.RunUntil(rig.Now + 2 * Minute, "FIC010");

        rig.Single().Should().BeEquivalentTo(new
        {
            LoopId = (string?)null, StartMs = start, EndMs = (long?)null, State = GapStates.Open, Origin = GapOrigins.Live,
        }, "the per-loop rows it replaces are removed");
    }

    [Fact]
    public async Task Silences_spread_over_more_than_5_minutes_stay_per_loop()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        rig.Live(loops);
        for (var quiet = 1; quiet <= 8; quiet++)            // FIC001..FIC009 go quiet 40 s apart: 5 min 20 s in all
            await rig.RunUntil(rig.Now + 40_000, loops[quiet..]);
        await rig.RunUntil(rig.Now + 11 * Minute, "FIC010");

        rig.Store.Rows.Should().HaveCount(9).And.OnlyContain(g => g.LoopId != null && g.State == GapStates.Open);
    }

    [Fact]
    public async Task Source_wide_gap_closes_at_90_percent_back_and_a_still_silent_loop_gets_its_own_gap()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        rig.Live(loops);
        var start = rig.Now - 200;
        await rig.RunUntil(rig.Now + 11 * Minute, "FIC010");    // nine silent together
        rig.Single().LoopId.Should().BeNull();

        var back = loops[..7].Append("FIC010").ToArray();
        rig.Live(back);
        await rig.RunUntil(rig.Now + 10_000, back);
        rig.Single().State.Should().Be(GapStates.Open, "8 of 10 have data again");

        rig.Live("FIC008");                                     // the ninth of ten
        var end = rig.Now - 200;
        await rig.RunUntil(rig.Now + 10_000, back.Append("FIC008").ToArray());

        rig.Store.Rows.Should().HaveCount(2);
        rig.Store.Rows.Should().ContainSingle(g => g.LoopId == null).Which.Should()
            .BeEquivalentTo(new { StartMs = start, EndMs = (long?)end, State = GapStates.Closed });
        rig.Store.Rows.Should().ContainSingle(g => g.LoopId == "FIC009").Which.Should().BeEquivalentTo(new
        {
            StartMs = start, EndMs = (long?)null, State = GapStates.Open, Origin = GapOrigins.Live,
        }, "a loop still silent gets its own gap from the source-wide start");
    }

    [Fact]
    public async Task Source_wide_gap_closes_when_its_silent_loops_are_retired()
    {
        var loops = Loops(10);
        var rig = new GapRig(loops);
        rig.Live(loops);
        var start = rig.Now - 200;
        await rig.RunUntil(rig.Now + 11 * Minute, "FIC010");
        var back = loops[..7].Append("FIC010").ToArray();
        rig.Live(back);
        var end = rig.Now - 200;
        await rig.RunUntil(rig.Now + 10_000, back);
        rig.Single().State.Should().Be(GapStates.Open, "8 of 10 have data again");

        await rig.Retire("FIC008");
        await rig.Retire("FIC009");                             // 8 of the 8 active loops have data
        await rig.RunUntil(rig.Now + 10_000, back);

        rig.Single().Should().BeEquivalentTo(new { LoopId = (string?)null, StartMs = start, EndMs = (long?)end, State = GapStates.Closed },
            "the retired loops get no gap of their own");
    }

    [Fact]
    public async Task Startup_after_downtime_records_gap_from_saved_state()
    {
        var rig = new GapRig("FIC101", "FIC102");
        var savedLong = rig.Now - 30 * Minute;   // FIC101: last emitted 30 min before this start
        var savedShort = rig.Now - 8 * Minute;   // FIC102: a quick restart
        rig.Detector.Seed("FIC101", savedLong);
        rig.Detector.Seed("FIC102", savedShort);

        rig.Detector.OnSample("FIC101", savedLong - 60 * Minute);   // a retained slow signal: not a new sample
        await rig.RunUntil(rig.Now + 10_000);
        rig.Store.Rows.Should().BeEmpty();

        rig.Live("FIC101", "FIC102");
        var first = rig.Now - 200;
        await rig.RunUntil(rig.Now + 10_000, "FIC101", "FIC102");

        rig.Single().Should().BeEquivalentTo(new
        {
            LoopId = "FIC101", StartMs = savedLong, EndMs = (long?)first, State = GapStates.Closed,
            Origin = GapOrigins.Startup,
        }, "FIC102's first sample is less than 10 minutes after its saved time");
    }

    [Fact]
    public async Task Loop_silent_for_10_min_after_startup_opens_a_STARTUP_gap_from_saved_state()
    {
        var rig = new GapRig("FIC101", "FIC102");
        var saved = rig.Now - 3 * Minute;
        rig.Detector.Seed("FIC101", saved);
        rig.Live("FIC102");

        await rig.RunUntil(rig.Now + 10 * Minute, "FIC102");

        rig.Single().Should().BeEquivalentTo(new
        {
            LoopId = "FIC101", StartMs = saved, EndMs = (long?)null, State = GapStates.Open, Origin = GapOrigins.Startup,
        });
    }

    [Fact]
    public async Task Retired_loop_does_not_open_gap()
    {
        var rig = new GapRig("FIC101", "FIC102", "FIC103");
        rig.Live("FIC101", "FIC102", "FIC103");
        await rig.Retire("FIC103");                 // the registry lists FIC103 inactive, and it stops sending

        await rig.RunUntil(rig.Now + 11 * Minute, "FIC101");

        rig.Single().LoopId.Should().Be("FIC102", "FIC103 is retired; FIC102 is an active loop gone quiet");
    }

    [Fact]
    public async Task Gaps_left_open_by_an_earlier_process_are_taken_over_and_closed_by_the_first_new_sample()
    {
        var rig = new GapRig("FIC101", "FIC102");
        var earlier = rig.Now - 40 * Minute;
        var leftOpen = new DataGap
        {
            GapId = Guid.NewGuid(), DataSourceId = Source, LoopId = "FIC101", StartMs = earlier,
            State = GapStates.Open, Origin = GapOrigins.Live,
        };
        rig.Store.Rows.Add(leftOpen);
        rig.Detector.Seed("FIC101", earlier - 1000);
        rig.Detector.Seed("FIC102", rig.Now - Minute);
        await rig.Detector.AdoptOpenAsync(default);

        rig.Live("FIC101", "FIC102");
        var first = rig.Now - 200;
        await rig.RunUntil(rig.Now + 10_000, "FIC101", "FIC102");

        rig.Single().Should().BeEquivalentTo(new { leftOpen.GapId, StartMs = earlier, EndMs = (long?)first, State = GapStates.Closed },
            "the open row is taken over: no second STARTUP row");
    }

    [Fact]
    public async Task Samples_and_sweeps_never_touch_the_store_and_a_failed_write_is_kept_and_retried_in_order()
    {
        var rig = new GapRig("FIC101", "FIC102");
        rig.Live("FIC101", "FIC102");
        var start = rig.Now - 200;
        rig.Advance(rig.Now + 11 * Minute, "FIC102");
        rig.Store.Calls.Should().Be(0, "a sample or a sweep only changes memory");

        rig.Store.FailNext = 1;
        (await rig.Detector.FlushAsync()).Should().BeFalse();
        rig.Store.Rows.Should().BeEmpty();

        rig.Live("FIC101");
        var end = rig.Now - 200;
        rig.Advance(rig.Now + 10_000, "FIC102");
        (await rig.Detector.FlushAsync()).Should().BeTrue();

        rig.Single().Should().BeEquivalentTo(new { StartMs = start, EndMs = (long?)end, State = GapStates.Closed },
            "the kept open is written before the close");
        rig.Store.Batches.Should().Be(1, "both changes go in one transaction");
    }

    [Fact]
    public async Task A_failed_register_write_is_logged_once_a_minute_and_changes_lost_at_stop_are_logged()
    {
        // Review Important 2: the warning could never fire (long.MinValue overflow), and nothing reported a lost write.
        var logs = new CapturingLoggerFactory();
        var rig = new GapRig(new GapOptions(), logs, "FIC101", "FIC102");
        rig.Live("FIC101", "FIC102");
        rig.Advance(rig.Now + 11 * Minute, "FIC102");
        rig.Store.FailNext = 4;   // three flushes and the stop

        (await rig.Detector.FlushAsync()).Should().BeFalse();
        (await rig.Detector.FlushAsync()).Should().BeFalse();
        logs.At(LogLevel.Warning, "register write failed").Should().HaveCount(1, "the second failure is within a minute");

        rig.Now += 61_000;
        (await rig.Detector.FlushAsync()).Should().BeFalse();
        logs.At(LogLevel.Warning, "register write failed").Should().HaveCount(2);

        await rig.Detector.DisposeAsync();
        logs.At(LogLevel.Warning, "not written at stop").Should().ContainSingle();
        rig.Store.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_outage_right_after_a_source_wide_gap_closes_gets_its_own_row()
    {
        // Review Minor 1: loops that came back and fell silent again, plus a loop still silent from the first outage,
        // merge again; the new row must not reuse the closed row's (source, NULL, start) key, or its insert is skipped.
        // 20 loops: the first outage leaves FIC016..FIC019 silent (they get split gaps, which never merge again); the
        // other 16 loops without a split gap fall silent again at once, and 15 of those 16 merge into a new row.
        var loops = Loops(20);
        var rig = new GapRig(new GapOptions(SourceWideShare: 0.8), loops);
        rig.Live(loops);
        var start = rig.Now - 200;
        await rig.RunUntil(rig.Now + 11 * Minute, "FIC020");      // FIC001..FIC019 silent together
        rig.Live(loops[..14]);                                     // 14 + FIC020 back, then silent again at once
        await rig.RunUntil(rig.Now + 11 * Minute, "FIC020");
        rig.Live("FIC015");                                        // the 16th of 20: the first gap ends here
        var end = rig.Now - 200;
        await rig.RunUntil(rig.Now + 30_000, "FIC015", "FIC020");

        var wide = rig.Store.Rows.Where(g => g.LoopId == null).ToList();
        wide.Should().HaveCount(2);
        wide.Should().ContainSingle(g => g.EndMs != null).Which.Should()
            .BeEquivalentTo(new { StartMs = start, EndMs = (long?)end, State = GapStates.Closed });
        wide.Should().ContainSingle(g => g.EndMs == null).Which.StartMs.Should().BeGreaterThanOrEqualTo(end,
            "the second outage starts where the first one's row ended");
        rig.Store.Rows.Where(g => g.LoopId != null).Select(g => g.LoopId).Should().BeEquivalentTo(loops[15..19],
            "the four loops still silent keep their own gaps");
    }
}
