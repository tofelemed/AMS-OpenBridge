// CHG-233 (Task 6.2d): every recalculation job holds at most Cplm:Backfill:MaxLoopsPerJob loops (default 20; 0 or less = no
// limit). A (segment, time chunk) part is split into loop batches; each batch is one analysis run and one job, run one after
// another. The batch is folded into the part's chunk number (time chunk x batches + batch), so run identity, ordering,
// idempotency key and the monitor's "all parts finished" check work unchanged over the larger part list.
// Peers need not share a job: the bounded job reads each loop's peers from the historian itself (RecalcLoopFn).
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillRecalcBatchTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static string[] Ids(int n) => Enumerable.Range(1, n).Select(i => $"LOOP-{i:D3}").ToArray();

    /// <summary>One segment, one chunk (27 Nov 10:15 .. 28 Nov 14:00 = 28 h of marks).</summary>
    private static BackfillRecalcPlan OneDay(int loops, int? maxLoops, int? maxHours = null) =>
        BackfillRecalcPlanner.Plan(Info("2026-11-27T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", loops: Ids(loops)),
            Ids(loops).Reverse().Select(i => Loop(i)).ToList(), 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(),
            maxMarkHoursPerJob: maxHours, maxLoopsPerJob: maxLoops);

    private static string Loaded(string[] loops) =>
        new BackfillRunEvent(BackfillGuid, "LOADED", loops, Ms("2026-11-27T10:00Z"), Ms("2026-11-28T10:00Z"), "FILL_GAPS", 4321,
            "ingestion", DateTimeOffset.Parse("2026-11-28T14:05Z")).ToJson();

    [Fact]
    public void Default_is_20_and_161_loops_in_one_chunk_give_9_parts_covering_every_loop_once()
    {
        new BackfillRecalcOptions().MaxLoopsPerJob.Should().Be(20);

        var plan = OneDay(161, new BackfillRecalcOptions().MaxLoopsPerJob);

        plan.Segments.Should().HaveCount(9);
        plan.Segments.Select(s => s.Loops.Count).Should().Equal(18, 18, 18, 18, 18, 18, 18, 18, 17);   // balanced: 8 x 18 + 17
        plan.Segments.Should().OnlyContain(s => s.Loops.Count <= 20);
        plan.Segments.Select(s => s.Chunk).Should().Equal(Enumerable.Range(0, 9), "the batch is the chunk number: distinct runs");
        plan.Segments.Should().OnlyContain(s => s.Index == 0 && s.FirstMarkMs == plan.Segments[0].FirstMarkMs && s.ReadFromMs == plan.Segments[0].ReadFromMs);
        var all = plan.Segments.SelectMany(s => s.Loops.Select(l => l.LoopId)).ToList();
        all.Should().Equal(Ids(161), "ordinal loop order, each loop once");
        plan.Segments.Sum(s => s.TargetCount).Should().Be(OneDay(161, 0).Segments.Sum(s => s.TargetCount));
        plan.Segments.All(s => s.Targets!.All(r => s.Loops.Any(l => l.LoopId == r.LoopId))).Should().BeTrue("a batch carries only its loops' targets");
    }

    [Fact]
    public void Two_segments_times_two_chunks_times_batches_are_numbered_chunk_major_and_in_order()
    {
        var a = new BackfillDeployment("hash-a", "hdpe", "SITE", "", false, Ms("2026-11-01T00:00Z"));
        var b = new BackfillDeployment("hash-b", "hdpe", "SITE", "", false, Ms("2026-11-26T03:07Z"));
        var bundles = new BackfillBundleHistory(new[] { a, b }, h => $$"""{"hash":"{{h}}"}""");

        var plan = BackfillRecalcPlanner.Plan(Info("2026-11-25T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", loops: Ids(5)),
            Ids(5).Select(i => Loop(i)).ToList(), 3, bundles, Array.Empty<StoredGateWindow>(), maxLoopsPerJob: 3);

        // segment 0 = 1 chunk; segment 1 = 2 chunks; each chunk = 2 batches (3 + 2 loops)
        plan.Segments.Select(s => (s.Index, s.Chunk, s.Loops.Count)).Should().Equal(
            (0, 0, 3), (0, 1, 2),
            (1, 0, 3), (1, 1, 2), (1, 2, 3), (1, 3, 2));
        plan.Segments.Select(s => s.FirstMarkMs).Should().Equal(
            Ms("2026-11-25T10:15Z"), Ms("2026-11-25T10:15Z"),
            Ms("2026-11-26T03:15Z"), Ms("2026-11-26T03:15Z"), Ms("2026-11-28T03:15Z"), Ms("2026-11-28T03:15Z"));   // time chunk first, then its batches
        plan.Segments.Select(s => s.Part).Distinct().Should().HaveCount(6);
    }

    [Fact]
    public void Zero_or_negative_is_no_limit_and_a_small_run_is_unchanged()
    {
        foreach (var off in new[] { 0, -1 })
        {
            var plan = OneDay(161, off);
            plan.Segments.Should().ContainSingle().Which.Loops.Should().HaveCount(161);
        }
        var small = OneDay(3, 20);
        small.Segments.Should().ContainSingle().Which.Chunk.Should().Be(0);
        small.Segments[0].Loops.Select(l => l.LoopId).Should().Equal(Ids(3));
    }

    [Fact]
    public void Manifest_loop_ids_are_the_batch_and_the_chunk_is_stored()
    {
        var plan = OneDay(45, 20);

        var manifest = JsonSerializer.Serialize(CplmRecomputeService.BackfillManifest(plan, plan.Segments[1]));

        var root = JsonDocument.Parse(manifest).RootElement;
        root.GetProperty("loop_ids").EnumerateArray().Select(e => e.GetString()).Should().Equal(Ids(45).Skip(15).Take(15));
        root.GetProperty("chunk").GetInt32().Should().Be(1);
        root.GetProperty("backfill_loop_ids").GetArrayLength().Should().Be(45, "the backfill's own loops stay whole");
    }

    [Fact]
    public async Task Monitor_is_done_only_after_every_batch_has_finished_one_job_at_a_time()
    {
        var rig = BackfillRecalcRig.Create(withHealth: true);
        foreach (var id in Ids(45)) rig.Store.Loops.Add(Loop(id));
        await rig.Consumer.HandleAsync(Loaded(Ids(45)), Now, Ct);
        rig.Flink.Submitted.Should().Equal(new[] { (0, 0) });

        rig.Flink.JobStates["job-0"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(0);
        rig.Flink.Submitted.Should().Equal((0, 0), (0, 1));
        rig.Published.Events.Select(e => e.State).Should().NotContain("DONE");
        var health = JsonSerializer.Serialize(await rig.Health!.SnapshotAsync(true, Ct), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var active = JsonDocument.Parse(health).RootElement.GetProperty("active");
        (active.GetProperty("chunk").GetInt32(), active.GetProperty("ofChunks").GetInt32()).Should().Be((2, 3), "/health: part 2 of 3");

        rig.Flink.JobStates["job-0.1"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddSeconds(60), Ct)).Should().Be(0);
        rig.Flink.Submitted.Should().Equal((0, 0), (0, 1), (0, 2));
        rig.Published.Events.Select(e => e.State).Should().NotContain("DONE", "the last batch has not run");

        rig.Flink.JobStates["job-0.2"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddSeconds(90), Ct)).Should().Be(1);
        rig.Published.Events.Last().State.Should().Be("DONE");
        rig.Published.Events.Count(e => e.State == "DONE").Should().Be(1);
        rig.Flink.Segments.SelectMany(s => s.Loops.Select(l => l.LoopId)).Should().Equal(Ids(45));
    }

    [Fact]
    public async Task Setting_changed_mid_backfill_replans_with_the_recorded_value_and_skips_no_loop()
    {
        var rig = BackfillRecalcRig.Create(settings: new BackfillRecalcOptions { MaxLoopsPerJob = 20 });
        foreach (var id in Ids(45)) rig.Store.Loops.Add(Loop(id));
        await rig.Consumer.HandleAsync(Loaded(Ids(45)), Now, Ct);
        rig.Store.Runs.Single().MaxLoopsPerJob.Should().Be(20, "recorded on the part when planned");
        rig.Flink.JobStates["job-0"] = "FINISHED";

        rig.Settings.MaxLoopsPerJob = 10;                   // changed (or deployed) while the backfill is open
        var restarted = rig.Restarted();
        (await restarted.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(0);
        restarted.Flink.JobStates["job-0.1"] = "FINISHED";
        await restarted.Monitor.TickAsync(Now.AddSeconds(60), Ct);
        restarted.Flink.JobStates["job-0.2"] = "FINISHED";
        (await restarted.Monitor.TickAsync(Now.AddSeconds(90), Ct)).Should().Be(1);

        restarted.Flink.Submitted.Should().Equal((0, 0), (0, 1), (0, 2));   // the same 3 parts of 15, not 5 of 9
        restarted.Flink.Segments.SelectMany(s => s.Loops.Select(l => l.LoopId)).Should().Equal(Ids(45));   // no loop skipped, none twice
        restarted.Published.Events.Last().State.Should().Be("DONE");
    }

    [Fact]
    public async Task Backfill_planned_before_batches_existed_replans_with_no_limit()
    {
        var rig = BackfillRecalcRig.Create(settings: new BackfillRecalcOptions { MaxLoopsPerJob = 0 });
        foreach (var id in Ids(45)) rig.Store.Loops.Add(Loop(id));
        await rig.Consumer.HandleAsync(Loaded(Ids(45)), Now, Ct);
        rig.Store.Runs[0] = rig.Store.Runs[0] with { MaxLoopsPerJob = null };   // a manifest without the key (older build)
        rig.Flink.JobStates["job-0"] = "FINISHED";

        rig.Settings.MaxLoopsPerJob = 20;                    // the new build's default
        var restarted = rig.Restarted();
        (await restarted.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(1, "the one part already ran: nothing left, DONE");

        restarted.Flink.Submitted.Should().Equal(new[] { (0, 0) });
        restarted.Flink.Segments.Single().Loops.Should().HaveCount(45);
        restarted.Published.Events.Last().State.Should().Be("DONE");
    }
}
