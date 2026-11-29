// CHG-239 (Task 6.2g): loop batches keep linked (peer) loops in one job; a re-plan cuts the parts it cut before; --series-cache.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillPeerBatchTests
{
    private static string Id(int i) => $"LOOP-{i:D3}";
    private static BackfillLoop[] Loops(int n) => Enumerable.Range(1, n).Select(i => Loop(Id(i))).ToArray();

    private static BackfillLoopLinks Links(params (int A, int B)[] pairs) =>
        new(pairs.Select(p => (Id(p.A), Id(p.B))).ToList());

    private static BackfillRecalcPlan PlanOf(IReadOnlyList<BackfillLoop> loops, int cap, BackfillBatchingInput? batching) =>
        BackfillRecalcPlanner.Plan(Info("2026-11-27T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", loops: loops.Select(l => l.LoopId).ToArray()),
            loops, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(), maxLoopsPerJob: cap, batching: batching);

    private static string[][] Parts(BackfillRecalcPlan p) => p.Segments.Select(s => s.Loops.Select(l => l.LoopId).ToArray()).ToArray();

    [Fact]
    public void Linked_loops_twenty_places_apart_share_a_batch()
    {
        var plan = PlanOf(Loops(60), 20, new BackfillBatchingInput(Links((1, 22))));

        var batch = Parts(plan).Single(b => b.Contains(Id(1)));
        batch.Should().Contain(Id(22));
        batch.Length.Should().BeLessOrEqualTo(20);
    }

    [Fact]
    public void A_component_of_25_with_cap_20_is_two_pieces_in_id_order()
    {
        var plan = PlanOf(Loops(25), 20, new BackfillBatchingInput(Links(Enumerable.Range(1, 24).Select(i => (i, i + 1)).ToArray())));

        Parts(plan).Should().Equal(new[]
        {
            Enumerable.Range(1, 20).Select(Id).ToArray(), Enumerable.Range(21, 5).Select(Id).ToArray()
        }, (a, b) => a.SequenceEqual(b));
    }

    [Fact]
    public void Same_inputs_same_batches_and_every_loop_exactly_once()
    {
        var links = new[] { (3, 41), (41, 17), (5, 6), (6, 30), (30, 5), (44, 2) };
        var a = PlanOf(Loops(45), 10, new BackfillBatchingInput(Links(links)));
        var b = PlanOf(Loops(45).Reverse().ToArray(), 10, new BackfillBatchingInput(Links(links.Reverse().ToArray())));

        Parts(a).Should().Equal(Parts(b), (x, y) => x.SequenceEqual(y));
        Parts(a).SelectMany(x => x).Should().BeEquivalentTo(Enumerable.Range(1, 45).Select(Id), o => o.WithoutStrictOrdering());
        Parts(a).SelectMany(x => x).Should().OnlyHaveUniqueItems();
        Parts(a).Should().OnlyContain(x => x.Length <= 10);
    }

    [Fact]
    public void A_replan_after_the_links_changed_cuts_the_same_parts()
    {
        var first = PlanOf(Loops(60), 20, new BackfillBatchingInput(Links((1, 22), (30, 55))));
        first.BatchesBySegment.Should().NotBeNull();

        var again = PlanOf(Loops(60), 20, new BackfillBatchingInput(Links((2, 58), (10, 11)), first.BatchesBySegment));

        Parts(again).Should().Equal(Parts(first), (x, y) => x.SequenceEqual(y));
    }

    [Fact]
    public void A_legacy_plan_without_the_marker_is_the_sorted_cut()
    {
        var legacy = PlanOf(Loops(45), 20, null);

        legacy.BatchesBySegment.Should().BeNull("a legacy plan writes no marker");
        Parts(legacy).Select(x => x.Length).Should().Equal(15, 15, 15);
        Parts(legacy)[0].Should().Equal(Enumerable.Range(1, 15).Select(Id));
    }

    [Fact]
    public void Without_any_link_the_cut_is_todays_near_equal_cut()
    {
        Parts(PlanOf(Loops(161), 20, new BackfillBatchingInput(Links()))).Select(x => x.Length).Should().Equal(18, 18, 18, 18, 18, 18, 18, 18, 17);
    }

    [Fact]
    public void The_marker_is_in_the_manifest_and_reads_back_and_an_old_manifest_reads_as_none()
    {
        var plan = PlanOf(Loops(30), 20, new BackfillBatchingInput(Links((1, 22))));
        var json = JsonSerializer.Serialize(CplmRecomputeService.BackfillManifest(plan, plan.Segments[0]));

        var row = BackfillRecalcStore.ParseRun(Guid.NewGuid(), "SUBMITTED", "job", DateTime.UtcNow, null, json)!;
        row.PeerBatches.Should().NotBeNull();
        row.PeerBatches![0].Select(b => b.ToArray()).Should().Equal(plan.BatchesBySegment![0].Select(b => b.ToArray()), (x, y) => x.SequenceEqual(y));

        var old = JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement.EnumerateObject().Where(p => p.Name != "peer_batches").ToDictionary(p => p.Name, p => p.Value));
        BackfillRecalcStore.ParseRun(Guid.NewGuid(), "SUBMITTED", "job", DateTime.UtcNow, null, old)!.PeerBatches.Should().BeNull();
    }

    [Fact]
    public void Starter_uses_the_links_for_a_new_backfill_and_the_sorted_cut_for_a_legacy_replan()
    {
        var rig = BackfillRecalcRig.Create(settings: new BackfillRecalcOptions { MaxLoopsPerJob = 20 });
        foreach (var l in Loops(60)) rig.Store.Loops.Add(l);
        rig.Store.Links.Add((Id(1), Id(22)));
        var info = Info("2026-11-27T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", loops: Loops(60).Select(l => l.LoopId).ToArray());

        var fresh = rig.Starter.PlanAsync(info, CancellationToken.None).Result;
        var legacy = rig.Starter.PlanAsync(info, CancellationToken.None, 20, null, legacyBatching: true).Result;

        Parts(fresh).Single(b => b.Contains(Id(1))).Should().Contain(Id(22));
        Parts(legacy).Single(b => b.Contains(Id(1))).Should().NotContain(Id(22), "the old release cut 1..20 | 21..40 | 41..60");
    }

    [Fact]
    public void Series_cache_goes_to_the_job_and_is_checked_at_start()
    {
        var plan = PlanOf(Loops(3), 20, null);
        var t = CplmRecomputeService.BackfillArgs(plan.Segments.Single(), Guid.NewGuid(), "kafka:9092", null, 2, BackfillRecalcModeTests.Clock, seriesCache: 7).Split(' ');
        t[Array.IndexOf(t, "--series-cache") + 1].Should().Be("7");
        new BackfillRecalcOptions().SeriesCache.Should().Be(4);

        foreach (var (v, ok) in new[] { (0, true), (32, true), (-1, false), (33, false) })
        {
            var r = new BackfillSettingsValidator().Validate(null, new BackfillRecalcOptions { SeriesCache = v });
            r.Succeeded.Should().Be(ok);
            if (!ok) r.FailureMessage.Should().Contain("Cplm:Backfill:SeriesCache");
        }
    }

    // ---- fix round 1 (I1, I2): a recorded segment keeps its batch positions when its loops changed ----
    private static BackfillRecalcPlan Recorded(IReadOnlyList<BackfillLoop> loops, int cap, BackfillRecalcPlan first, List<string>? warnings = null) =>
        PlanOf(loops, cap, new BackfillBatchingInput(BackfillLoopLinks.None, first.BatchesBySegment, warnings is null ? null : warnings.Add));

    private static Dictionary<int, string[]> ByChunk(BackfillRecalcPlan p) => p.Segments.ToDictionary(s => s.Chunk, s => s.Loops.Select(l => l.LoopId).ToArray());

    [Fact]
    public void A_loop_no_longer_in_the_segment_leaves_its_batch_and_no_other_loop_moves_or_repeats()
    {
        var first = PlanOf(Loops(60), 20, new BackfillBatchingInput(Links((1, 22))));
        var warnings = new List<string>();

        var again = Recorded(Loops(60).Where(l => l.LoopId != Id(5)).ToArray(), 20, first, warnings);

        var (a, b) = (ByChunk(first), ByChunk(again));
        b.Keys.Should().Equal(a.Keys);
        foreach (var chunk in a.Keys) b[chunk].Should().Equal(a[chunk].Where(id => id != Id(5)));
        b.Values.SelectMany(x => x).Should().OnlyHaveUniqueItems();
        warnings.Should().ContainSingle().Which.Should().Contain("segment 0").And.Contain("removed 1").And.Contain("added 0");
    }

    [Fact]
    public void A_batch_emptied_by_removals_is_an_empty_slot_no_part_and_no_chunk_number_moves()
    {
        var first = PlanOf(Loops(60), 20, new BackfillBatchingInput(Links((1, 22))));
        var emptied = first.Segments[1].Loops.Select(l => l.LoopId).ToHashSet();

        var again = Recorded(Loops(60).Where(l => !emptied.Contains(l.LoopId)).ToArray(), 20, first);

        again.Segments.Select(s => s.Chunk).Should().Equal(first.Segments.Select(s => s.Chunk).Where(c => c != 1));
        again.BatchesBySegment![0].Should().HaveCount(first.BatchesBySegment![0].Count).And.Contain(b => b.Count == 0);
        ByChunk(again)[2].Should().Equal(ByChunk(first)[2]);
    }

    [Fact]
    public void A_loop_added_goes_to_one_trailing_batch_and_the_recorded_batches_do_not_change()
    {
        var first = PlanOf(Loops(60), 20, new BackfillBatchingInput(Links((1, 22))));
        var warnings = new List<string>();

        var again = Recorded(Loops(61), 20, first, warnings);

        var (a, b) = (ByChunk(first), ByChunk(again));
        foreach (var chunk in a.Keys) b[chunk].Should().Equal(a[chunk]);
        b[a.Count].Should().Equal(Id(61));
        warnings.Should().ContainSingle().Which.Should().Contain("removed 0").And.Contain("added 1");
    }

    [Fact]
    public void A_record_is_honoured_when_the_loops_now_fit_one_job()
    {
        var first = PlanOf(Loops(10), 5, new BackfillBatchingInput(Links((1, 2))));

        var again = Recorded(Loops(10).Where(l => l.LoopId != Id(3)).ToArray(), 20, first);

        ByChunk(again).Should().HaveCount(2);
        ByChunk(again)[0].Should().Equal(ByChunk(first)[0].Where(id => id != Id(3)));
        ByChunk(again)[1].Should().Equal(ByChunk(first)[1]);
    }

    [Fact]
    public void A_segment_without_a_record_is_the_sorted_cut_with_a_warning()
    {
        var warnings = new List<string>();
        var plan = PlanOf(Loops(45), 20, new BackfillBatchingInput(BackfillLoopLinks.None,
            new Dictionary<int, IReadOnlyList<IReadOnlyList<string>>>(), warnings.Add));

        Parts(plan).Select(x => x.Length).Should().Equal(15, 15, 15);
        warnings.Should().ContainSingle().Which.Should().Contain("segment 0").And.Contain("no record");
    }

    // ---- fix round 2: recorded slots keep their numbers over several time chunks; trailing batches number after them ----
    private static BackfillRecalcPlan Hours12(IReadOnlyList<BackfillLoop> loops, BackfillBatchingInput batching) =>
        BackfillRecalcPlanner.Plan(Info("2026-11-27T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", loops: loops.Select(l => l.LoopId).ToArray()),
            loops, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(), maxMarkHoursPerJob: 12, maxLoopsPerJob: 20, batching: batching);

    private static void EveryLoopAndTimeChunkOnce(BackfillRecalcPlan p, IEnumerable<string> loops, int timeChunks)
    {
        var parts = p.Segments.SelectMany(s => s.Loops.Select(l => (l.LoopId, s.FirstMarkMs))).ToList();
        parts.Should().OnlyHaveUniqueItems();
        parts.Select(x => x.FirstMarkMs).Distinct().Should().HaveCount(timeChunks);
        parts.Select(x => x.LoopId).Distinct().Should().BeEquivalentTo(loops);
        parts.Should().HaveCount(loops.Count() * timeChunks);
        p.Segments.Select(s => s.Chunk).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void An_added_loop_runs_in_every_time_chunk_under_numbers_after_the_recorded_range()
    {
        var first = Hours12(Loops(40), new BackfillBatchingInput(BackfillLoopLinks.None));
        first.Segments.Select(s => s.Chunk).Should().Equal(0, 1, 2, 3, 4, 5);

        var again = Hours12(Loops(41), new BackfillBatchingInput(BackfillLoopLinks.None, first.BatchesBySegment));

        var (a, b) = (ByChunk(first), ByChunk(again));
        foreach (var chunk in a.Keys) b[chunk].Should().Equal(a[chunk], $"recorded part {chunk} keeps its number and loops");
        new[] { 6, 7, 8 }.Select(c => b[c]).Should().OnlyContain(x => x.SequenceEqual(new[] { Id(41) }));
        EveryLoopAndTimeChunkOnce(again, Loops(41).Select(l => l.LoopId), 3);
    }

    [Fact]
    public void An_added_and_a_removed_loop_together_keep_every_recorded_number()
    {
        var first = Hours12(Loops(40), new BackfillBatchingInput(BackfillLoopLinks.None));
        var now = Loops(41).Where(l => l.LoopId != Id(7)).ToArray();

        var again = Hours12(now, new BackfillBatchingInput(BackfillLoopLinks.None, first.BatchesBySegment));

        var (a, b) = (ByChunk(first), ByChunk(again));
        foreach (var chunk in a.Keys) b[chunk].Should().Equal(a[chunk].Where(id => id != Id(7)));
        new[] { 6, 7, 8 }.Select(c => b[c]).Should().OnlyContain(x => x.SequenceEqual(new[] { Id(41) }));
        EveryLoopAndTimeChunkOnce(again, now.Select(l => l.LoopId), 3);
        again.BatchesBySegment![0].Should().HaveCount(3);
    }
}
