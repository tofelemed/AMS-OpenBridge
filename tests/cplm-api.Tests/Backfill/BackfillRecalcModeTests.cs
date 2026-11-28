// CHG-233 (data-gap backfill, Task 3.4c): the evidence-clock job arguments and the run mode end to end.
//   --plant-time-zone / --plant-day-start / --evidence-boundary-kinds are the live Long / Fusion jobs' clock (the resolved IANA
//   zone of Cpm:PlantTimeZone, Cpm:PlantDayStart, Cplm:Backfill:EvidenceBoundaryKinds default 12h,24h);
//   a RECALCULATE_ALL LOADED event (ingestion sends it by default, owner decision 28 Nov) targets every mark of the range, a
//   FILL_GAPS event only the missing / incomplete ones; the mode is written to the run's manifest.
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Kpi;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillRecalcModeTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>The default evidence clock (UTC, midnight, 12h and 24h) for the tests that are about something else.</summary>
    internal static readonly BackfillEvidenceClock Clock = new("UTC", "00:00", "12h,24h");

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static Dictionary<string, string> ArgsOf(BackfillEvidenceClock clock)
    {
        var plan = BackfillRecalcPlanner.Plan(Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z"),
            new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>());
        var t = CplmRecomputeService.BackfillArgs(plan.Segments.Single(), Guid.NewGuid(), "kafka:9092", null, 2, clock).Split(' ');
        return Enumerable.Range(0, t.Length / 2).ToDictionary(i => t[i * 2], i => t[i * 2 + 1]);
    }

    [Fact]
    public void Job_arguments_carry_the_plant_zone_day_start_and_boundary_kinds()
    {
        var a = ArgsOf(new BackfillEvidenceClock("Asia/Tehran", "06:00", "12h,24h"));

        a["--plant-time-zone"].Should().Be("Asia/Tehran", "an IANA zone goes through unchanged");
        a["--plant-day-start"].Should().Be("06:00");
        a["--evidence-boundary-kinds"].Should().Be("12h,24h");
    }

    [Fact]
    public void Evidence_clock_is_the_live_jobs_clock_from_configuration()
    {
        var plant = CplmRecomputeService.EvidenceClock(Config((PlantClock.ConfigKey, "IR"), (PlantClock.DayStartKey, "06:00")));
        plant.ZoneId.Should().Be("Asia/Tehran", "IR resolves to its IANA id, never an offset like +03:30");
        plant.DayStart.Should().Be("06:00");
        plant.BoundaryKinds.Should().Be("12h,24h", "the live default");

        CplmRecomputeService.EvidenceClock(Config((PlantClock.ConfigKey, "Europe/Berlin"))).ZoneId.Should().Be("Europe/Berlin");
        CplmRecomputeService.EvidenceClock(Config((PlantClock.ConfigKey, "UTC"))).DayStart.Should().Be("00:00");
        CplmRecomputeService.EvidenceClock(Config((PlantClock.ConfigKey, "UTC"), ("Cplm:Backfill:EvidenceBoundaryKinds", "24h")))
            .BoundaryKinds.Should().Be("24h");
        CplmRecomputeService.EvidenceClock(Config((PlantClock.ConfigKey, "UTC"), ("Cplm:Backfill:EvidenceBoundaryKinds", "")))
            .BoundaryKinds.Should().Be("none", "empty switches boundary evidence off, as the live submitter passes it");
    }

    private static string Loaded(string? mode, string to = "2026-11-27T10:00Z")
    {
        var json = new BackfillRunEvent(BackfillGuid, "LOADED", new[] { "FIC-101" }, Ms("2026-11-25T10:00Z"), Ms(to), mode ?? "FILL_GAPS",
            4321, "ingestion", DateTimeOffset.Parse("2026-11-28T14:05Z")).ToJson();
        return mode is null ? json.Replace("\"mode\":\"FILL_GAPS\",", "") : json;
    }

    /// <summary>One loop with complete stored rows from 26 Nov 00:00 to 12:00 (both kinds).</summary>
    private static BackfillRecalcRig Rig()
    {
        var rig = BackfillRecalcRig.Create(settings: BackfillRecalcRig.OneJobPerSegment());
        rig.Store.Loops.Add(Loop("FIC-101"));
        foreach (var kind in BackfillRecalcPlanner.DefaultWindowKinds)
            for (var m = Ms("2026-11-26T00:00Z"); m <= Ms("2026-11-26T12:00Z"); m += BackfillRecalcPlanner.MarkMs)
                rig.Store.Stored.Add(new StoredGateWindow("FIC-101", kind, m, Incomplete: false));
        return rig;
    }

    private static object? ManifestMode(BackfillRecalcRig rig, BackfillRecalcSegment segment) =>
        CplmRecomputeService.BackfillManifest(BackfillRecalcPlanner.Plan(rig.Store.Runs.Single().Info, rig.Store.Loops, 0,
            BackfillBundleHistory.None, Array.Empty<StoredGateWindow>()), segment)["mode"];

    [Fact]
    public async Task Recalculate_all_event_targets_every_mark_and_fill_gaps_keeps_the_gap_query()
    {
        var all = Rig();
        await all.Consumer.HandleAsync(Loaded("RECALCULATE_ALL"), Now, Ct);
        var allSegment = all.Flink.Segments.Single();
        allSegment.Targets.Should().BeNull("every 12h / 24h mark of the range is a target, complete rows included: no list is sent");
        all.Store.Runs.Single().Info.Mode.Should().Be("RECALCULATE_ALL");
        ManifestMode(all, allSegment).Should().Be("RECALCULATE_ALL", "the result consumer reads the mode from the manifest");

        var gaps = Rig();
        await gaps.Consumer.HandleAsync(Loaded("FILL_GAPS"), Now, Ct);
        var gapSegment = gaps.Flink.Segments.Single();
        gapSegment.Targets.Should().NotBeNull("complete stored rows are left alone");
        gapSegment.Targets!.Count(r => r.WindowKind == "12h").Should().Be(2, "the ranges before and after the complete rows");
        ManifestMode(gaps, gapSegment).Should().Be("FILL_GAPS");
    }

    [Fact]
    public async Task Recalculate_all_still_leaves_missing_marks_of_the_last_30_minutes_to_live()
    {
        var rig = Rig();
        // to = 27 Nov 14:00: the last mark is 28 Nov 14:00; now is 14:05, so the missing marks 13:45 and 14:00 belong to the live job
        await rig.Consumer.HandleAsync(Loaded("RECALCULATE_ALL", "2026-11-27T14:00Z"), Now, Ct);

        var targets = rig.Flink.Segments.Single().Targets!;
        targets.Max(r => r.ToMs).Should().Be(Ms("2026-11-28T13:30Z"));
        targets.Where(r => r.WindowKind == "12h").Should().ContainSingle("the complete stored rows inside the range are targets too, so one range")
            .Which.FromMs.Should().Be(Ms("2026-11-25T10:15Z"));
    }

    [Fact]
    public async Task Event_without_a_mode_reads_as_fill_gaps()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(null), Now, Ct);

        rig.Store.Runs.Single().Info.Mode.Should().Be("FILL_GAPS");
        rig.Flink.Segments.Single().Targets.Should().NotBeNull("the old gap query");
    }
}
