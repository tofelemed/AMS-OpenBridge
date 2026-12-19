// CHG-233 (data-gap backfill, Task 3.4): the plan of the bounded recalculation after a backfill has loaded, without a
// database. Exact values from the plan: firstMark = the first 15-min mark after `from`; lastMark = min(`to` floored + 24 h,
// now floored); readFrom = firstMark - 24 h - P x 15 min with P = max(3, the loops' largest persistenceWindows); a range
// whose first mark is older than now - 13 days is historian only; fill-gaps targets are the 4 h / 12 h / 24 h marks whose
// LIVE row is missing (not later than now - 30 min) or INSUFFICIENT_DATA; the range is cut at configuration deployments.
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Kpi;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillRecalcPlannerTests
{
    internal static readonly Guid BackfillGuid = Guid.Parse("0b0f11a0-0000-4000-8000-000000000233");

    internal static long Ms(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds();

    internal static BackfillLoop Loop(string id, string type = "FIC") => new(id, "hdpe", type);

    internal static BackfillRunInfo Info(string from, string to, string now, string mode = "FILL_GAPS", params string[] loops) =>
        new(BackfillGuid, loops.Length == 0 ? new[] { "FIC-101" } : loops, Ms(from), Ms(to), mode, 1234, Ms(now));

    private static BackfillBundleHistory Bundles(params BackfillDeployment[] deployments) =>
        new(deployments, hash => $$"""{"hash":"{{hash}}"}""");

    [Fact]
    public void Scenario1_plan()
    {
        var w = BackfillRecalcPlanner.Window(Ms("2026-11-27T07:00Z"), Ms("2026-11-27T12:00Z"), Ms("2026-11-27T16:05Z"), persistenceWindows: 2);

        w.FirstMarkMs.Should().Be(Ms("2026-11-27T07:15Z"), "the window ending 07:00 holds nothing of the backfill");
        w.LastMarkMs.Should().Be(Ms("2026-11-27T16:00Z"), "12:00 + 24 h is later than now floored");
        w.PersistenceWindows.Should().Be(3, "P is at least 3");
        w.ReadFromMs.Should().Be(Ms("2026-11-24T07:15Z"), "07:15 - 24 h - (3 - 1) x 24 h: CHG-421 disjoint persistence warm-up");
        w.HistorianOnly.Should().BeFalse();

        BackfillRecalcPlanner.Window(Ms("2026-11-27T07:00Z"), Ms("2026-11-27T12:00Z"), Ms("2026-11-27T16:05Z"), persistenceWindows: 5)
            .ReadFromMs.Should().Be(Ms("2026-11-22T07:15Z"), "P = the loops' largest persistenceWindows when above 3: 24 h + 4 x 24 h");

        var plan = BackfillRecalcPlanner.Plan(Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z"),
            new[] { Loop("FIC-101") }, 0, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>());
        var s = plan.Segments.Should().ContainSingle().Subject;
        (s.Index, s.FirstMarkMs, s.LastMarkMs, s.ReadFromMs).Should().Be((0, Ms("2026-11-27T07:15Z"), Ms("2026-11-27T16:00Z"), Ms("2026-11-24T07:15Z")));
        s.BundleHash.Should().BeNull("no bundle was ever deployed: the job takes no bundle arguments");
        s.BundlePropertiesJson.Should().BeNull();
        s.TargetCount.Should().Be(2 * 34, "07:15 .. 15:30 for 12 h and 24 h (4 h is never fused); 15:45 and 16:00 are left to the live job");
        s.HasWork.Should().BeTrue();
    }

    [Fact]
    public void Scenario2_plan()
    {
        var w = BackfillRecalcPlanner.Window(Ms("2026-11-26T20:00Z"), Ms("2026-11-27T09:00Z"), Ms("2026-11-27T21:05Z"), 3);

        w.FirstMarkMs.Should().Be(Ms("2026-11-26T20:15Z"));
        w.LastMarkMs.Should().Be(Ms("2026-11-27T21:00Z"));
        w.ReadFromMs.Should().Be(Ms("2026-11-23T20:15Z"));
    }

    [Fact]
    public void Range_older_than_13_days_is_historian_only()
    {
        var old = BackfillRecalcPlanner.Plan(Info("2026-11-14T10:00Z", "2026-11-15T10:00Z", "2026-11-28T14:05Z"),
            new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>());

        old.HistorianOnly.Should().BeTrue("first mark 14 Nov 10:15 is older than now - 13 days (15 Nov 14:05)");
        old.Segments.Should().BeEmpty();
        BackfillRecalcPlanner.TooOld.Should().Be("results too old to recalculate");

        BackfillRecalcPlanner.Window(Ms("2026-11-15T14:00Z"), Ms("2026-11-16T10:00Z"), Ms("2026-11-28T14:05Z"), 3)
            .HistorianOnly.Should().BeFalse("first mark 15 Nov 14:15 is inside the 13 days");
    }

    [Fact]
    public void Missing_marks_in_last_30_min_are_left_to_live()
    {
        var stored = new[]
        {
            new StoredGateWindow("FIC-101", "12h", Ms("2026-11-27T16:00Z"), Incomplete: true),
            new StoredGateWindow("FIC-101", "12h", Ms("2026-11-27T10:00Z"), Incomplete: false),
        };

        var targets = BackfillRecalcPlanner.Targets(new[] { "FIC-101" }, Ms("2026-11-27T07:15Z"), Ms("2026-11-27T16:00Z"),
            Ms("2026-11-27T16:05Z"), "FILL_GAPS", stored).ToHashSet();

        targets.Should().Contain(new BackfillTarget("FIC-101", "12h", Ms("2026-11-27T15:30Z")), "missing, and not later than now - 30 min");
        targets.Should().NotContain(new BackfillTarget("FIC-101", "12h", Ms("2026-11-27T15:45Z")), "missing and newer: the live job writes it");
        targets.Should().NotContain(new BackfillTarget("FIC-101", "24h", Ms("2026-11-27T16:00Z")));
        targets.Should().Contain(new BackfillTarget("FIC-101", "12h", Ms("2026-11-27T16:00Z")), "an incomplete row is a target up to the last mark");
        targets.Should().NotContain(new BackfillTarget("FIC-101", "12h", Ms("2026-11-27T10:00Z")), "a complete row is left alone in fill-gaps mode");
        targets.Should().HaveCount(2 * 34 - 1 + 1);
        targets.Should().NotContain(t => t.WindowKind == "4h", "the live Fusion job fuses 12 h and 24 h only");

        var all = BackfillRecalcPlanner.Targets(new[] { "FIC-101" }, Ms("2026-11-27T07:15Z"), Ms("2026-11-27T16:00Z"),
            Ms("2026-11-27T16:05Z"), "RECALCULATE_ALL", stored).ToHashSet();
        all.Should().Contain(new BackfillTarget("FIC-101", "12h", Ms("2026-11-27T10:00Z")), "recalculate-all takes complete rows too");
        all.Should().NotContain(new BackfillTarget("FIC-101", "12h", Ms("2026-11-27T15:45Z")), "two writers would give two rows for one window");
    }

    [Fact]
    public void Three_day_backfill_plan()
    {
        var plan = BackfillRecalcPlanner.Plan(Info("2026-11-25T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", loops: new[] { "FIC-101", "FIC-102" }),
            new[] { Loop("FIC-101"), Loop("FIC-102") }, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>());

        plan.FirstMarkMs.Should().Be(Ms("2026-11-25T10:15Z"));
        plan.LastMarkMs.Should().Be(Ms("2026-11-28T14:00Z"));
        plan.ReadFromMs.Should().Be(Ms("2026-11-22T10:15Z"));
        // CHG-233 (3.4b): 75.75 h of marks, at most 48 h per job (Cplm:Backfill:MaxMarkHoursPerJob): two chunks, each warmed up
        plan.Segments.Select(s => (s.Index, s.Chunk, s.ReadFromMs)).Should().Equal(
            (0, 0, Ms("2026-11-22T10:15Z")), (0, 1, Ms("2026-11-24T10:15Z")));
        plan.Segments.Should().OnlyContain(s => s.Loops.Select(l => l.LoopId).SequenceEqual(new[] { "FIC-101", "FIC-102" }));

        var marks = new List<long>();
        for (var m = plan.FirstMarkMs; m <= plan.LastMarkMs; m += BackfillRecalcPlanner.MarkMs) marks.Add(m);
        var marun = PlantClock.Parse("IR").WithDayStart("06:00");
        BackfillRecalcPlanner.PlantDays(marks, marun, plan.FirstMarkMs, plan.LastMarkMs).Should().Equal(
            new DateOnly(2026, 11, 25), new DateOnly(2026, 11, 26), new DateOnly(2026, 11, 27), new DateOnly(2026, 11, 28));
    }

    [Fact]
    public void Bundle_change_inside_range_gives_two_segments()
    {
        // two loop types (two class packs) under one site bundle: the range is cut at the deployment only (ruling, 28 Nov)
        var a = new BackfillDeployment("hash-a", "hdpe", "SITE", "", false, Ms("2026-11-01T00:00Z"));
        var b = new BackfillDeployment("hash-b", "hdpe", "SITE", "", false, Ms("2026-11-26T03:07Z"));

        // the deployment cut alone (the 48 h chunking of 3.4b: BackfillRecalcChunkTests)
        var plan = BackfillRecalcPlanner.Plan(Info("2026-11-25T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", loops: new[] { "FIC-101", "LIC-201" }),
            new[] { Loop("FIC-101"), Loop("LIC-201", "LIC") }, 3, Bundles(a, b), Array.Empty<StoredGateWindow>(),
            maxMarkHoursPerJob: BackfillRecalcRig.WholeRangeHours);

        plan.Segments.Should().HaveCount(2, "one deployment inside the range, no split per class pack");
        var (first, second) = (plan.Segments[0], plan.Segments[1]);
        (first.Index, first.FirstMarkMs, first.LastMarkMs, first.BundleHash).Should().Be((0, Ms("2026-11-25T10:15Z"), Ms("2026-11-26T03:00Z"), "hash-a"));
        (second.Index, second.FirstMarkMs, second.LastMarkMs, second.BundleHash).Should().Be((1, Ms("2026-11-26T03:15Z"), Ms("2026-11-28T14:00Z"), "hash-b"),
            "a window decides at its end: the first end at or after 03:07 is 03:15");
        second.ReadFromMs.Should().Be(Ms("2026-11-23T03:15Z"), "each segment warms up before its own first mark");
        first.BundlePropertiesJson.Should().Be("""{"hash":"hash-a"}""", "the deployed bundle's own layer values, as the live engine gets them");
        second.BundlePropertiesJson.Should().Be("""{"hash":"hash-b"}""");
        first.Loops.Select(l => l.LoopId).Should().Equal("FIC-101", "LIC-201");
        second.Loops.Select(l => l.LoopId).Should().Equal("FIC-101", "LIC-201");
        ((long)first.TargetCount + second.TargetCount).Should().Be(2 * 2 * ((Ms("2026-11-28T13:30Z") - Ms("2026-11-25T10:15Z")) / BackfillRecalcPlanner.MarkMs + 1));
    }

    [Fact]
    public void Loop_version_cuts_only_its_own_loop_and_an_inherit_version_returns_to_the_site_bundle()
    {
        var site = new BackfillDeployment("hash-site", "hdpe", "SITE", "", false, Ms("2026-11-01T00:00Z"));
        var own = new BackfillDeployment("hash-loop", "hdpe", "LOOP", "FIC-102", false, Ms("2026-11-26T00:00Z"));
        var inherit = new BackfillDeployment("hash-inherit", "hdpe", "LOOP", "FIC-102", true, Ms("2026-11-27T00:00Z"));
        var otherSite = new BackfillDeployment("hash-other", "other", "SITE", "", false, Ms("2026-11-26T12:00Z"));

        var plan = BackfillRecalcPlanner.Plan(Info("2026-11-25T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", loops: new[] { "FIC-101", "FIC-102" }),
            new[] { Loop("FIC-101"), Loop("FIC-102") }, 3, Bundles(site, own, inherit, otherSite), Array.Empty<StoredGateWindow>(),
            maxMarkHoursPerJob: BackfillRecalcRig.WholeRangeHours);   // the deployment cuts alone

        // FIC-101 runs under the site bundle throughout (another loop's version and another site's bundle do not cut it);
        // FIC-102: site bundle, its own version from 26 Nov, back to the site bundle when the inherit version takes over
        plan.Segments.Select(s => (string.Join(",", s.Loops.Select(l => l.LoopId)), s.FirstMarkMs, s.LastMarkMs, s.BundleHash)).Should().Equal(
            ("FIC-102", Ms("2026-11-25T10:15Z"), Ms("2026-11-25T23:45Z"), "hash-site"),
            ("FIC-101", Ms("2026-11-25T10:15Z"), Ms("2026-11-28T14:00Z"), "hash-site"),
            ("FIC-102", Ms("2026-11-26T00:00Z"), Ms("2026-11-26T23:45Z"), "hash-loop"),
            ("FIC-102", Ms("2026-11-27T00:00Z"), Ms("2026-11-28T14:00Z"), "hash-site"));
        plan.Segments.Select(s => s.Index).Should().Equal(0, 1, 2, 3);
    }

    [Fact]
    public void Profile_bundle_governs_only_the_loops_of_its_class_pack()
    {
        // a PROFILE deployment is a deployment like any other: it cuts the loops it governs, not the others
        var site = new BackfillDeployment("hash-site", "hdpe", "SITE", "", false, Ms("2026-11-01T00:00Z"));
        var levels = new BackfillDeployment("hash-level", "hdpe", "PROFILE", "LEVEL_INTEGRATING", false, Ms("2026-11-27T10:00Z"));

        var plan = BackfillRecalcPlanner.Plan(Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z", loops: new[] { "FIC-101", "LIC-201" }),
            new[] { Loop("FIC-101"), Loop("LIC-201", "LIC") }, 3, Bundles(site, levels), Array.Empty<StoredGateWindow>());

        plan.Segments.Select(s => (string.Join(",", s.Loops.Select(l => l.LoopId)), s.FirstMarkMs, s.BundleHash)).Should().Equal(
            ("LIC-201", Ms("2026-11-27T07:15Z"), "hash-site"),
            ("FIC-101", Ms("2026-11-27T07:15Z"), "hash-site"),
            ("LIC-201", Ms("2026-11-27T10:00Z"), "hash-level"));
    }

    [Fact]
    public void Bundle_properties_are_the_layer_values_the_live_engine_applies()
    {
        // EffectiveBundleSelector.apply: the SITE, PROFILE and LOOP layer contents in the bundle's layer order, null and
        // RESET_TO_INHERITED leave the lower value, FACTORY and REGIME are not applied. Two keys can set one profile field
        // (G5 / G6.period_min_s -> tauMinS), so the key written last comes last.
        const string layers = """
            [{"kind":"FACTORY","content":{"G0.coverage_min":0.5}},
             {"kind":"SITE","content":{"G5.period_min_s":10,"G6.period_min_s":15,"G0.coverage_min":0.9,"G12.settle_band":0.5}},
             {"kind":"PROFILE","ref":"FLOW_FAST_SELF_REG","content":{"G0.coverage_min":"RESET_TO_INHERITED"}},
             {"kind":"LOOP","ref":"FIC-101","content":{"G5.period_min_s":20,"G11.freeze_dwell_s":null}},
             {"kind":"REGIME","ref":"FIC-101@low","content":{"G0.coverage_min":0.1}}]
            """;

        BackfillRecalcPlanner.LiveBundleProperties(layers).Should().Be(
            """{"G6.period_min_s":15,"G0.coverage_min":0.9,"G12.settle_band":0.5,"G5.period_min_s":20}""");
        BackfillRecalcPlanner.LiveBundleProperties("[]").Should().Be("{}");
    }

    [Fact]
    public void Segment_without_a_target_has_no_work_and_every_mark_is_sent_as_no_list()
    {
        var info = Info("2026-11-27T07:00Z", "2026-11-27T08:00Z", "2026-11-27T20:05Z");
        var complete = new List<StoredGateWindow>();
        foreach (var kind in BackfillRecalcPlanner.DefaultWindowKinds)
            for (var m = Ms("2026-11-27T07:15Z"); m <= Ms("2026-11-27T20:00Z"); m += BackfillRecalcPlanner.MarkMs)
                complete.Add(new StoredGateWindow("FIC-101", kind, m, Incomplete: false));

        BackfillRecalcPlanner.Plan(info, new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, complete)
            .Segments.Should().ContainSingle().Which.HasWork.Should().BeFalse("nothing is missing or incomplete");

        var all = BackfillRecalcPlanner.Plan(info with { Mode = "RECALCULATE_ALL" }, new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, complete)
            .Segments.Single();
        all.Targets.Should().BeNull("every mark is a target: --targets-b64 is left out");
        all.HasWork.Should().BeTrue();
    }

    [Fact]
    public void Window_ending_at_a_plant_day_end_also_invalidates_the_day_it_closes()
    {
        // a stored KPI day D is classified as of DayEnd(D) (window_end <= as-of): the window ending at 06:00 decides the day
        // before, while DayOf(06:00) is the day it opens
        var clock = PlantClock.Utc.WithDayStart("06:00");
        var w = BackfillRecalcPlanner.Window(Ms("2026-11-27T05:50Z"), Ms("2026-11-27T05:55Z"), Ms("2026-11-27T20:05Z"), 3);
        w.FirstMarkMs.Should().Be(Ms("2026-11-27T06:00Z"));

        BackfillRecalcPlanner.PlantDays(new[] { w.FirstMarkMs }, clock, w.FirstMarkMs, w.LastMarkMs)
            .Should().Equal(new DateOnly(2026, 11, 26), new DateOnly(2026, 11, 27));
        BackfillRecalcPlanner.PlantDays(new[] { Ms("2026-11-27T06:15Z") }, clock, w.FirstMarkMs, w.LastMarkMs)
            .Should().Equal(new DateOnly(2026, 11, 27));
    }

    [Fact]
    public void Planned_target_ends_are_the_segment_marks_that_have_a_target()
    {
        var info = Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z");
        var incomplete = new[] { new StoredGateWindow("FIC-101", "12h", Ms("2026-11-27T16:00Z"), Incomplete: true) };
        var segment = BackfillRecalcPlanner.Plan(info, new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, incomplete).Segments.Single();

        BackfillRecalcPlanner.TargetEnds(segment).Should().Equal(
            new BackfillEndRange(Ms("2026-11-27T07:15Z"), Ms("2026-11-27T15:30Z")),
            new BackfillEndRange(Ms("2026-11-27T16:00Z"), Ms("2026-11-27T16:00Z")));
        BackfillRecalcPlanner.Expand(BackfillRecalcPlanner.TargetEnds(segment)).Should().HaveCount(34 + 1);
        BackfillRecalcPlanner.TargetEnds(segment with { Targets = null })
            .Should().Equal(new[] { new BackfillEndRange(segment.FirstMarkMs, segment.LastMarkMs) }, "every mark of the segment");
    }

    [Fact]
    public void Window_kinds_follow_the_setting()
    {
        // the live Fusion job fuses only its fuse-window-kinds (default 12h,24h): no 4 h gate result ever exists
        BackfillRecalcPlanner.DefaultWindowKinds.Should().Equal("12h", "24h");
        BackfillRecalcOptions.ParseWindowKinds(null).Should().Equal("12h", "24h");
        BackfillRecalcOptions.ParseWindowKinds("  ").Should().Equal("12h", "24h");
        BackfillRecalcOptions.ParseWindowKinds(" 24h , 12H,24h,").Should().Equal("12h", "24h");
        new BackfillRecalcOptions().Kinds.Should().Equal("12h", "24h");

        var only24 = BackfillRecalcPlanner.Targets(new[] { "FIC-101" }, Ms("2026-11-27T07:15Z"), Ms("2026-11-27T16:00Z"),
            Ms("2026-11-27T16:05Z"), "FILL_GAPS", Array.Empty<StoredGateWindow>(), new[] { "24h" });
        only24.Should().HaveCount(34).And.OnlyContain(t => t.WindowKind == "24h");

        var widened = BackfillRecalcPlanner.Plan(Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z"),
            new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(),
            BackfillRecalcOptions.ParseWindowKinds("4h,12h,24h"));
        widened.Segments.Single().TargetCount.Should().Be(3 * 34, "if the Fusion job's setting ever changes, the setting follows it");
    }

    [Fact]
    public void Targets_are_sent_as_ranges_of_consecutive_marks()
    {
        var t = new[] { "07:15", "07:30", "07:45", "09:00" }.Select(h => new BackfillTarget("FIC-101", "4h", Ms($"2026-11-27T{h}Z")))
            .Append(new BackfillTarget("FIC-101", "12h", Ms("2026-11-27T07:15Z")));

        BackfillRecalcPlanner.Ranges(t).Should().Equal(
            new BackfillTargetRange("FIC-101", "4h", Ms("2026-11-27T07:15Z"), Ms("2026-11-27T07:45Z")),
            new BackfillTargetRange("FIC-101", "4h", Ms("2026-11-27T09:00Z"), Ms("2026-11-27T09:00Z")),
            new BackfillTargetRange("FIC-101", "12h", Ms("2026-11-27T07:15Z"), Ms("2026-11-27T07:15Z")));
    }
}

/// <summary>The bounded job's arguments (plan Task 3.2 table) for one segment, built without Flink.</summary>
public sealed class BackfillRecalcPlannerArgumentTests
{
    private static string Decode(string b64) => Encoding.UTF8.GetString(Convert.FromBase64String(b64));

    private static Dictionary<string, string> Parse(string args)
    {
        var tokens = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var map = new Dictionary<string, string>();
        for (var i = 0; i < tokens.Length; i += 2) map[tokens[i]] = tokens[i + 1];
        tokens.Length.Should().Be(map.Count * 2, "every argument has one value");
        return map;
    }

    [Fact]
    public void Arguments_follow_the_task_3_2_table()
    {
        var run = Guid.Parse("7a7a7a7a-0000-4000-8000-000000000001");
        var info = BackfillRecalcPlannerTests.Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z", loops: new[] { "FIC-101", "FIC-102" });
        var asset = Guid.Parse("a55e7000-0000-4000-8000-000000000101");
        var plan = BackfillRecalcPlanner.Plan(info, new[] { new BackfillLoop("FIC-101", "hdpe", "FIC", asset), BackfillRecalcPlannerTests.Loop("FIC-102") }, 3,
            new BackfillBundleHistory(new[] { new BackfillDeployment("hash-a", "hdpe", "SITE", "", false, 0) }, _ => """{"G0.min_completeness":0.95}"""),
            Array.Empty<StoredGateWindow>());
        var segment = plan.Segments.Single();

        var a = Parse(CplmRecomputeService.BackfillArgs(segment, run, "kafka:9092", "root.hdpe.cpm", 2, BackfillRecalcModeTests.Clock));

        a["--analysis-run-id"].Should().Be(run.ToString());
        a["--read-from-ms"].Should().Be(segment.ReadFromMs.ToString(CultureInfo.InvariantCulture));
        a["--first-mark-ms"].Should().Be(BackfillRecalcPlannerTests.Ms("2026-11-27T07:15Z").ToString(CultureInfo.InvariantCulture));
        a["--last-mark-ms"].Should().Be(BackfillRecalcPlannerTests.Ms("2026-11-27T16:00Z").ToString(CultureInfo.InvariantCulture));
        a["--parallelism"].Should().Be("2");
        a["--bundle-hash"].Should().Be("hash-a");
        Decode(a["--bundle-properties-b64"]).Should().Be("""{"G0.min_completeness":0.95}""");
        a["--brokers"].Should().Be("kafka:9092");

        var loops = JsonDocument.Parse(Decode(a["--loops-b64"])).RootElement.EnumerateArray().ToList();
        loops.Should().HaveCount(2);
        var loop = loops[0];
        loop.GetProperty("loop_id").GetString().Should().Be("FIC-101");
        loop.GetProperty("site").GetString().Should().Be("hdpe");
        loop.GetProperty("loop_type").GetString().Should().Be("FIC");
        loop.GetProperty("iotdb_device").GetString().Should().Be("root.hdpe.cpm.FIC_101");
        loop.GetProperty("asset_uuid").GetString().Should().Be(asset.ToString(), "recalculated rows carry the live rows' asset id");
        loops[1].GetProperty("asset_uuid").ValueKind.Should().Be(JsonValueKind.Null, "a loop without a known asset sends null");

        var ranges = JsonDocument.Parse(Decode(a["--targets-b64"])).RootElement.EnumerateArray().ToList();
        ranges.Should().HaveCount(4, "per loop, one range per window kind (12 h, 24 h): 07:15 .. 15:30");
        ranges[0].GetProperty("loop_id").GetString().Should().Be("FIC-101");
        ranges[0].GetProperty("window_kind").GetString().Should().Be("12h");
        ranges[0].GetProperty("from_ms").GetInt64().Should().Be(BackfillRecalcPlannerTests.Ms("2026-11-27T07:15Z"));
        ranges[0].GetProperty("to_ms").GetInt64().Should().Be(BackfillRecalcPlannerTests.Ms("2026-11-27T15:30Z"));
    }

    [Fact]
    public void No_bundle_and_every_mark_leave_their_arguments_out()
    {
        // last mark 27 Nov 08:00 (to + 24 h) is older than now - 30 min: no mark is left to the live job
        var info = BackfillRecalcPlannerTests.Info("2026-11-26T07:00Z", "2026-11-26T08:00Z", "2026-11-27T20:05Z", "RECALCULATE_ALL");
        var segment = BackfillRecalcPlanner.Plan(info, new[] { BackfillRecalcPlannerTests.Loop("FIC-101") }, 3,
            BackfillBundleHistory.None, Array.Empty<StoredGateWindow>()).Segments.Single();

        var args = CplmRecomputeService.BackfillArgs(segment, Guid.NewGuid(), "kafka:9092", null, 2, BackfillRecalcModeTests.Clock);

        args.Should().NotContain("--targets-b64").And.NotContain("--bundle-hash").And.NotContain("--bundle-properties-b64");
        CplmRecomputeService.BackfillIdempotencyKey(BackfillRecalcPlannerTests.BackfillGuid, 3, 0)
            .Should().Be("backfill:0b0f11a0-0000-4000-8000-000000000233:3:0", "CHG-233 (3.4b): one run per segment and chunk");
        CplmRecomputeService.BackfillEntryClass.Should().Be("com.ams.flink.cplm.backfill.CplmBackfillRecalcJob");
    }
}
