// CHG-233 (data-gap backfill, Task 3.4b): long recalculations are split into several Flink jobs to bound memory. The bounded
// job holds each loop's whole read range in memory (7 days: about 0.6 GB per subtask for a 5 s loop with 2 peers, up to about
// 2.9 GB for a 1 s loop, against a plant TaskManager of about 3.5 GB). After the cuts at configuration deployments, every
// segment is split again so that no job calculates more than Cplm:Backfill:MaxMarkHoursPerJob (default 48) hours of marks.
// Each chunk warms up on its own (read-from = chunk first mark - 24 h - P x 15 min), carries only its own target ranges, has
// its own idempotency key backfill:{id}:{segment}:{chunk}, and runs after the previous one; DONE follows the LAST chunk.
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Kpi;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillRecalcChunkTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static BackfillRunInfo ThreeDays(params string[] loops) =>
        Info("2026-11-25T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", loops: loops.Length == 0 ? new[] { "FIC-101", "FIC-102" } : loops);

    private static IEnumerable<long> Marks(long from, long to)
    {
        for (var m = from; m <= to; m += BackfillRecalcPlanner.MarkMs) yield return m;
    }

    /// <summary>Every (loop, kind, window end) a submission makes the job emit.</summary>
    private static IEnumerable<(string, string, long)> Windows(BackfillRecalcSegment s) =>
        s.Targets is null
            ? from l in s.Loops from k in BackfillRecalcPlanner.DefaultWindowKinds from m in Marks(s.FirstMarkMs, s.LastMarkMs) select (l.LoopId, k, m)
            : from r in s.Targets from m in Marks(r.FromMs, r.ToMs) select (r.LoopId, r.WindowKind, m);

    private static string Decode(string b64) => Encoding.UTF8.GetString(Convert.FromBase64String(b64));

    [Fact]
    public void Three_day_plan_gives_two_48_hour_chunks_each_with_its_own_read_from_and_targets()
    {
        // one complete 24 h row inside the first chunk, so its targets travel as ranges with a hole
        var stored = new[] { new StoredGateWindow("FIC-101", "24h", Ms("2026-11-26T12:00Z"), Incomplete: false) };

        var plan = BackfillRecalcPlanner.Plan(ThreeDays(), new[] { Loop("FIC-101"), Loop("FIC-102") }, 3, BackfillBundleHistory.None, stored);

        plan.Segments.Should().HaveCount(2, "25 Nov 10:15 .. 28 Nov 14:00 is 75.75 h of marks: two jobs of at most 48 h");
        var (first, second) = (plan.Segments[0], plan.Segments[1]);
        (first.Index, first.Chunk, first.FirstMarkMs, first.LastMarkMs, first.ReadFromMs).Should().Be(
            (0, 0, Ms("2026-11-25T10:15Z"), Ms("2026-11-27T10:00Z"), Ms("2026-11-22T10:15Z")), "192 marks = 48 h");
        (second.Index, second.Chunk, second.FirstMarkMs, second.LastMarkMs, second.ReadFromMs).Should().Be(
            (0, 1, Ms("2026-11-27T10:15Z"), Ms("2026-11-28T14:00Z"), Ms("2026-11-24T10:15Z")),
            "each chunk warms up before its own first mark: 27 Nov 10:15 - 24 h - (3 - 1) x 24 h (CHG-421)");
        first.Loops.Should().Equal(second.Loops);

        first.Targets.Should().Equal(
            new BackfillTargetRange("FIC-101", "12h", Ms("2026-11-25T10:15Z"), Ms("2026-11-27T10:00Z")),
            new BackfillTargetRange("FIC-101", "24h", Ms("2026-11-25T10:15Z"), Ms("2026-11-26T11:45Z")),
            new BackfillTargetRange("FIC-101", "24h", Ms("2026-11-26T12:15Z"), Ms("2026-11-27T10:00Z")),
            new BackfillTargetRange("FIC-102", "12h", Ms("2026-11-25T10:15Z"), Ms("2026-11-27T10:00Z")),
            new BackfillTargetRange("FIC-102", "24h", Ms("2026-11-25T10:15Z"), Ms("2026-11-27T10:00Z")));
        first.TargetCount.Should().Be(4 * 192 - 1);
        second.Targets.Should().HaveCount(4).And.OnlyContain(r => r.FromMs == Ms("2026-11-27T10:15Z") && r.ToMs == Ms("2026-11-28T13:30Z"),
            "only the ranges inside the chunk; 13:45 and 14:00 are left to the live job");
        second.TargetCount.Should().Be(4 * 110);

        var whole = BackfillRecalcPlanner.Plan(ThreeDays(), new[] { Loop("FIC-101"), Loop("FIC-102") }, 3, BackfillBundleHistory.None, stored,
            maxMarkHoursPerJob: BackfillRecalcRig.WholeRangeHours).Segments.SelectMany(Windows).ToList();
        var chunked = plan.Segments.SelectMany(Windows).ToList();
        chunked.Should().HaveCount(whole.Count, "no window is lost or sent twice");
        chunked.ToHashSet().SetEquals(whole).Should().BeTrue();

        var a = CplmRecomputeService.BackfillArgs(second, Guid.NewGuid(), "kafka:9092", "root.hdpe.cpm", 2, BackfillRecalcModeTests.Clock).Split(' ');
        string Arg(string name) => a[Array.IndexOf(a, name) + 1];
        Arg("--read-from-ms").Should().Be(Ms("2026-11-24T10:15Z").ToString(CultureInfo.InvariantCulture));
        Arg("--first-mark-ms").Should().Be(Ms("2026-11-27T10:15Z").ToString(CultureInfo.InvariantCulture));
        Arg("--last-mark-ms").Should().Be(Ms("2026-11-28T14:00Z").ToString(CultureInfo.InvariantCulture));
        JsonDocument.Parse(Decode(Arg("--targets-b64"))).RootElement.EnumerateArray()
            .Should().HaveCount(4).And.OnlyContain(r => r.GetProperty("from_ms").GetInt64() == Ms("2026-11-27T10:15Z"));

        CplmRecomputeService.BackfillIdempotencyKey(BackfillGuid, 0, 1).Should().Be("backfill:0b0f11a0-0000-4000-8000-000000000233:0:1",
            "one analysis run per chunk");
    }

    [Fact]
    public void Max_mark_hours_per_job_follows_the_setting()
    {
        new BackfillRecalcOptions().MaxMarkHoursPerJob.Should().Be(48);
        Chunks(24).Should().Equal(
            (Ms("2026-11-25T10:15Z"), Ms("2026-11-26T10:00Z")), (Ms("2026-11-26T10:15Z"), Ms("2026-11-27T10:00Z")),
            (Ms("2026-11-27T10:15Z"), Ms("2026-11-28T10:00Z")), (Ms("2026-11-28T10:15Z"), Ms("2026-11-28T14:00Z")));
        Chunks(0).Should().HaveCount(2, "a setting below 1 h is read as the default 48 h");
        Chunks(BackfillRecalcRig.WholeRangeHours).Should().ContainSingle();

        static IEnumerable<(long, long)> Chunks(int hours) =>
            BackfillRecalcPlanner.Plan(ThreeDays("FIC-101"), new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(),
                maxMarkHoursPerJob: hours).Segments.Select(s => (s.FirstMarkMs, s.LastMarkMs));
    }

    [Fact]
    public void Deployment_inside_the_range_and_chunking_give_segments_times_chunks()
    {
        var a = new BackfillDeployment("hash-a", "hdpe", "SITE", "", false, Ms("2026-11-01T00:00Z"));
        var b = new BackfillDeployment("hash-b", "hdpe", "SITE", "", false, Ms("2026-11-26T03:07Z"));
        var bundles = new BackfillBundleHistory(new[] { a, b }, hash => $$"""{"hash":"{{hash}}"}""");
        var loops = new[] { Loop("FIC-101"), Loop("LIC-201", "LIC") };

        var plan = BackfillRecalcPlanner.Plan(ThreeDays("FIC-101", "LIC-201"), loops, 3, bundles, Array.Empty<StoredGateWindow>());

        // segment 0 (hash-a) is 16.75 h: one chunk; segment 1 (hash-b) is 58.75 h: two chunks
        plan.Segments.Select(s => (s.Index, s.Chunk, s.FirstMarkMs, s.LastMarkMs, s.ReadFromMs, s.BundleHash)).Should().Equal(
            (0, 0, Ms("2026-11-25T10:15Z"), Ms("2026-11-26T03:00Z"), Ms("2026-11-22T10:15Z"), "hash-a"),
            (1, 0, Ms("2026-11-26T03:15Z"), Ms("2026-11-28T03:00Z"), Ms("2026-11-23T03:15Z"), "hash-b"),
            (1, 1, Ms("2026-11-28T03:15Z"), Ms("2026-11-28T14:00Z"), Ms("2026-11-25T03:15Z"), "hash-b"));
        plan.Segments.Select(s => s.BundlePropertiesJson).Should().Equal("""{"hash":"hash-a"}""", """{"hash":"hash-b"}""", """{"hash":"hash-b"}""");
        plan.Segments.Should().OnlyContain(s => s.Loops.Select(l => l.LoopId).SequenceEqual(new[] { "FIC-101", "LIC-201" }));
        plan.Segments.Should().OnlyContain(s => s.Targets == null || s.Targets.All(r => r.FromMs >= s.FirstMarkMs && r.ToMs <= s.LastMarkMs),
            "each chunk carries only the ranges inside it");
        plan.Segments[2].Targets.Should().OnlyContain(r => r.FromMs == Ms("2026-11-28T03:15Z") && r.ToMs == Ms("2026-11-28T13:30Z"));

        var whole = BackfillRecalcPlanner.Plan(ThreeDays("FIC-101", "LIC-201"), loops, 3, bundles, Array.Empty<StoredGateWindow>(),
            maxMarkHoursPerJob: BackfillRecalcRig.WholeRangeHours);
        whole.Segments.Should().HaveCount(2);
        plan.Segments.SelectMany(Windows).ToHashSet().SetEquals(whole.Segments.SelectMany(Windows)).Should().BeTrue();
        plan.Segments.Sum(s => s.TargetCount).Should().Be(whole.Segments.Sum(s => s.TargetCount));

        BackfillRecalcPlanner.Plan(ThreeDays("FIC-101", "LIC-201"), loops, 3, bundles, Array.Empty<StoredGateWindow>(), maxMarkHoursPerJob: 24)
            .Segments.Select(s => (s.Index, s.Chunk)).Should().Equal((0, 0), (1, 0), (1, 1), (1, 2));
    }

    [Fact]
    public async Task Done_only_after_the_last_chunk_with_counts_and_days_over_all_chunks()
    {
        var rig = BackfillRecalcRig.Create(PlantClock.Parse("IR").WithDayStart("06:00"));
        rig.Store.Loops.Add(Loop("FIC-101"));
        await rig.Consumer.HandleAsync(Loaded(), Now, Ct);
        rig.Flink.Submitted.Should().Equal(new[] { (0, 0) }, "one bounded job at a time: the first chunk");
        var first = rig.Store.Runs.Single();
        rig.Store.Updated.Add(new UpdatedGateWindow(first.AnalysisRunId, Ms("2026-11-26T02:00Z"), 3));

        rig.Flink.JobStates["job-0"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(0, "the second chunk is still to run");
        rig.Flink.Submitted.Should().Equal((0, 0), (0, 1));
        rig.Flink.Segments[1].ReadFromMs.Should().Be(Ms("2026-11-24T10:15Z"));
        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING");
        rig.Store.Invalidated.Should().BeEmpty();
        rig.Store.Closed.Should().BeEmpty();

        var second = rig.Store.Runs.Single(r => r.Chunk == 1);
        rig.Store.Updated.Add(new UpdatedGateWindow(second.AnalysisRunId, Ms("2026-11-28T02:00Z"), 2));
        (await rig.Monitor.TickAsync(Now.AddSeconds(60), Ct)).Should().Be(0, "the last chunk's job is running");
        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING");

        rig.Flink.JobStates["job-0.1"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddSeconds(90), Ct)).Should().Be(1);

        var done = rig.Published.Events.Last();
        (done.State, done.ResultsUpdated, done.DaysUpdated, done.Error).Should().Be(("DONE", 5L, 4L, (string?)null),
            "rows of both chunks; chunk 0 plans 25-27 Nov, chunk 1 27-28 Nov (Iran, day start 06:00)");
        rig.Store.Invalidated.Should().Equal(
            (new DateOnly(2026, 11, 25), first.AnalysisRunId), (new DateOnly(2026, 11, 26), first.AnalysisRunId),
            (new DateOnly(2026, 11, 27), first.AnalysisRunId), (new DateOnly(2026, 11, 28), second.AnalysisRunId));
        rig.Published.Events.Count(e => e.State == "DONE").Should().Be(1);
        rig.Store.Closed.Should().Contain(BackfillGuid);
        rig.Flink.Submitted.Should().HaveCount(2);
    }

    [Fact]
    public async Task Redelivered_loaded_event_submits_no_new_chunk()
    {
        var rig = BackfillRecalcRig.Create();
        rig.Store.Loops.Add(Loop("FIC-101"));

        (await rig.Consumer.HandleAsync(Loaded(), Now, Ct)).Should().Be(BackfillRunEventOutcome.Started);
        (await rig.Consumer.HandleAsync(Loaded(), Now.AddMinutes(1), Ct)).Should().Be(BackfillRunEventOutcome.AlreadyStarted);
        rig.Flink.Submitted.Should().Equal(new[] { (0, 0) });

        rig.Flink.JobStates["job-0"] = "FINISHED";
        await rig.Monitor.TickAsync(Now.AddMinutes(2), Ct);
        rig.Flink.Submitted.Should().Equal((0, 0), (0, 1));

        (await rig.Consumer.HandleAsync(Loaded(), Now.AddMinutes(3), Ct)).Should().Be(BackfillRunEventOutcome.AlreadyStarted);
        await rig.Monitor.TickAsync(Now.AddMinutes(4), Ct);
        rig.Flink.Submitted.Should().Equal(new[] { (0, 0), (0, 1) }, "neither the redelivery nor the next pass submits a chunk again");
        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING");
    }

    [Fact]
    public async Task Chunk_without_a_target_is_skipped_and_the_others_keep_their_numbers()
    {
        var rig = BackfillRecalcRig.Create();
        rig.Store.Loops.Add(Loop("FIC-101"));
        foreach (var kind in BackfillRecalcPlanner.DefaultWindowKinds)
            foreach (var m in Marks(Ms("2026-11-25T10:15Z"), Ms("2026-11-27T10:00Z")))
                rig.Store.Stored.Add(new StoredGateWindow("FIC-101", kind, m, Incomplete: false));   // chunk 0 is complete

        await rig.Consumer.HandleAsync(Loaded(), Now, Ct);
        rig.Flink.Submitted.Should().Equal(new[] { (0, 1) }, "the first chunk has nothing to calculate");

        rig.Flink.JobStates["job-0.1"] = "FINISHED";
        // a row the job stored (final review B-I2: a DONE that changed no row invalidates no day; BackfillJobTimeoutTests)
        rig.Store.Updated.Add(new UpdatedGateWindow(rig.Store.Runs.Single().AnalysisRunId, Ms("2026-11-27T12:00Z"), 1));
        (await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(1);
        rig.Published.Events.Last().State.Should().Be("DONE");
        rig.Store.Invalidated.Select(d => d.Day).Should().Equal(new[] { new DateOnly(2026, 11, 27), new DateOnly(2026, 11, 28) },
            "only the planned days of the chunk that ran");
    }

    [Fact]
    public void Chunk_is_kept_on_the_run_and_an_older_run_reads_as_chunk_0()
    {
        var plan = BackfillRecalcPlanner.Plan(ThreeDays(), new[] { Loop("FIC-101"), Loop("FIC-102") }, 3, BackfillBundleHistory.None,
            Array.Empty<StoredGateWindow>());
        var manifest = JsonSerializer.Serialize(CplmRecomputeService.BackfillManifest(plan, plan.Segments[1]));
        var created = new DateTime(2026, 11, 28, 14, 6, 0, DateTimeKind.Utc);

        var row = BackfillRecalcStore.ParseRun(Guid.NewGuid(), "SUBMITTED", "job-9", created, null, manifest)!;

        (row.Segment, row.Chunk, row.FirstMarkMs, row.LastMarkMs).Should().Be((0, 1, plan.FirstMarkMs, plan.LastMarkMs),
            "the backfill's marks stay the whole range; the chunk's own marks are its planned target ends");
        row.TargetEnds.Should().Equal(new BackfillEndRange(Ms("2026-11-27T10:15Z"), Ms("2026-11-28T13:30Z")));
        JsonDocument.Parse(manifest).RootElement.GetProperty("chunk").GetInt32().Should().Be(1);

        var older = """{"backfill_id":"0b0f11a0-0000-4000-8000-000000000233","segment":2,"mode":"FILL_GAPS"}""";
        BackfillRecalcStore.ParseRun(Guid.NewGuid(), "FINISHED", null, created, null, older)!.Chunk.Should().Be(0);
    }

    private static string Loaded() =>
        new BackfillRunEvent(BackfillGuid, "LOADED", new[] { "FIC-101" }, Ms("2026-11-25T10:00Z"), Ms("2026-11-28T10:00Z"), "FILL_GAPS", 4321,
            "ingestion", DateTimeOffset.Parse("2026-11-28T14:05Z")).ToJson();
}
