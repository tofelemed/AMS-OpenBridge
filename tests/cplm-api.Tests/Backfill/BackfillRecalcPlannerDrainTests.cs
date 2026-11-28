// CHG-233 (data-gap backfill, Task 3.4, fix round 1): DONE waits for the result consumer. The job's rows reach
// analytics.cplm_gate_results only through CplmResultConsumerService, asynchronously; so when Flink reports FINISHED the
// monitor snapshots the gate-results topic's end offsets (the job's records all lie below them) and publishes DONE - with
// the rows counted and the planned plant days invalidated - only once the consumer has processed past them, or after
// Cplm:Backfill:CompletionTimeoutMinutes (30) with the note "some results were still arriving".
using FluentAssertions;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillRecalcPlannerDrainTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static async Task<(BackfillRecalcRig Rig, BackfillRunRow Run)> Started()
    {
        var rig = BackfillRecalcRig.Create(settings: BackfillRecalcRig.OneJobPerSegment());   // one job: the drain alone (3.4b chunks elsewhere)
        rig.Store.Loops.Add(Loop("FIC-101"));
        var loaded = new BackfillRunEvent(BackfillGuid, "LOADED", new[] { "FIC-101" }, Ms("2026-11-25T10:00Z"), Ms("2026-11-28T10:00Z"),
            "FILL_GAPS", 4321, "ingestion", DateTimeOffset.Parse("2026-11-28T14:05Z")).ToJson();
        await rig.Consumer.HandleAsync(loaded, Now, Ct);
        return (rig, rig.Store.Runs.Single());
    }

    [Fact]
    public async Task Done_is_held_until_the_result_consumer_has_passed_the_finish_offsets()
    {
        var (rig, run) = await Started();
        rig.EndOffsets.EndOffsets = new() { [0] = 1000, [1] = 400, [2] = 0 };   // partition 2 holds nothing
        rig.Positions.Record(0, 120);
        rig.Flink.JobStates["job-0"] = "FINISHED";

        (await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(0, "the job's rows are still in the topic");
        rig.Store.Runs.Single().State.Should().Be("FINISHED");
        rig.Store.Runs.Single().ResultEndOffsets.Should().BeEquivalentTo(new Dictionary<int, long> { [0] = 1000, [1] = 400, [2] = 0 },
            "the snapshot is kept on the run, so a restart keeps waiting for the same offsets");
        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING");
        rig.Store.Invalidated.Should().BeEmpty();

        rig.EndOffsets.EndOffsets = new() { [0] = 5000, [1] = 5000 };            // live traffic moves the ends on: the snapshot counts
        rig.Positions.Record(0, 999);
        (await rig.Monitor.TickAsync(Now.AddSeconds(60), Ct)).Should().Be(0, "partition 1 is not past 399 yet");
        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING");

        rig.Store.Updated.Add(new UpdatedGateWindow(run.AnalysisRunId, Ms("2026-11-26T12:00Z"), 7));   // stored meanwhile
        rig.Positions.Record(1, 399);
        (await rig.Monitor.TickAsync(Now.AddSeconds(90), Ct)).Should().Be(1);

        var done = rig.Published.Events.Last();
        (done.State, done.ResultsUpdated, done.DaysUpdated, done.Error).Should().Be(("DONE", 7L, 4L, (string?)null));
        rig.Store.Invalidated.Should().HaveCount(4);
        rig.EndOffsets.Snapshots.Should().Be(1, "one snapshot, taken when Flink reported FINISHED");
    }

    [Fact]
    public async Task Done_after_the_completion_timeout_says_some_results_were_still_arriving()
    {
        var (rig, run) = await Started();
        rig.EndOffsets.EndOffsets = new() { [0] = 1000 };
        rig.Positions.Record(0, 10);
        rig.Store.Updated.Add(new UpdatedGateWindow(run.AnalysisRunId, Ms("2026-11-26T12:00Z"), 3));
        rig.Flink.JobStates["job-0"] = "FINISHED";

        (await rig.Monitor.TickAsync(Now, Ct)).Should().Be(0);
        (await rig.Monitor.TickAsync(Now.AddMinutes(29), Ct)).Should().Be(0, "30 minutes from FINISHED");
        (await rig.Monitor.TickAsync(Now.AddMinutes(31), Ct)).Should().Be(1);

        var done = rig.Published.Events.Last();
        (done.State, done.ResultsUpdated, done.DaysUpdated, done.Error).Should().Be(("DONE", 3L, 4L, "some results were still arriving"));
        rig.Store.Invalidated.Should().HaveCount(4, "the planned days are invalidated even so");
        rig.Store.Closed.Should().Contain(BackfillGuid);
    }

    [Fact]
    public async Task Run_marked_finished_elsewhere_gets_its_snapshot_before_the_wait()
    {
        // GET /analysis-runs/{id} can mark a run FINISHED itself (CplmRecomputeService.GetAnalysisRunAsync)
        var (rig, _) = await Started();
        rig.Store.Runs[0] = rig.Store.Runs[0] with { State = "FINISHED" };
        rig.EndOffsets.EndOffsets = new() { [0] = 50 };

        (await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(0);
        rig.Store.Runs.Single().ResultEndOffsets.Should().ContainKey(0);

        rig.Positions.Record(0, 49);
        (await rig.Monitor.TickAsync(Now.AddSeconds(60), Ct)).Should().Be(1);
        rig.Published.Events.Last().State.Should().Be("DONE");
    }

    // CHG-233 (Task 3.5, re-review minor of 3.4): a job Flink no longer knows (ARCHIVED) is judged by its rows - only once the
    // result consumer has caught up with the topic as it stood when the job was found gone, as for FINISHED
    [Fact]
    public async Task Archived_job_waits_for_the_result_consumer_before_its_rows_decide()
    {
        var (rig, run) = await Started();
        rig.EndOffsets.EndOffsets = new() { [0] = 1000 };
        rig.Positions.Record(0, 10);
        rig.Flink.JobStates["job-0"] = "ARCHIVED";

        (await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(0, "the job's rows may still be in the topic");
        rig.Store.Runs.Single().State.Should().Be("SUBMITTED", "neither FINISHED nor FAILED before the consumer has caught up");
        rig.Store.Runs.Single().ResultEndOffsets.Should().BeEquivalentTo(new Dictionary<int, long> { [0] = 1000 });
        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING");

        rig.Store.Updated.Add(new UpdatedGateWindow(run.AnalysisRunId, Ms("2026-11-26T12:00Z"), 5));   // stored meanwhile
        rig.Positions.Record(0, 999);
        (await rig.Monitor.TickAsync(Now.AddSeconds(60), Ct)).Should().Be(1);

        rig.Store.Runs.Single().State.Should().Be("FINISHED");
        var done = rig.Published.Events.Last();
        (done.State, done.ResultsUpdated).Should().Be(("DONE", 5L));
        rig.EndOffsets.Snapshots.Should().Be(1, "the snapshot taken when the job was found gone is the one waited for");
    }

    [Fact]
    public async Task Archived_job_without_rows_fails_only_after_the_completion_timeout()
    {
        var (rig, _) = await Started();
        rig.EndOffsets.EndOffsets = new() { [0] = 1000 };
        rig.Flink.JobStates["job-0"] = "ARCHIVED";

        (await rig.Monitor.TickAsync(Now, Ct)).Should().Be(0);
        (await rig.Monitor.TickAsync(Now.AddMinutes(29), Ct)).Should().Be(0, "still waiting for the consumer");
        (await rig.Monitor.TickAsync(Now.AddMinutes(31), Ct)).Should().Be(1);

        rig.Store.Runs.Single().State.Should().Be("FAILED");
        rig.Published.Events.Last().State.Should().Be("FAILED");
    }

    [Fact]
    public void Positions_keep_the_newest_processed_offset_per_partition()
    {
        var positions = new GateResultsPositions();
        positions.Record(0, 10);
        positions.Record(0, 7);      // a rebalance replay of older offsets never moves the position back
        positions.Record(3, 2);

        positions.Processed().Should().BeEquivalentTo(new Dictionary<int, long> { [0] = 10, [3] = 2 });
    }

    [Theory]
    [InlineData(100L, 99L, true)]     // the last record below the end offset is processed
    [InlineData(100L, 98L, false)]
    [InlineData(0L, null, true)]      // an empty partition holds nothing to wait for
    [InlineData(100L, null, false)]   // nothing processed on that partition yet
    public void Drain_passes_once_every_partition_is_processed_up_to_its_end(long end, long? processed, bool passed)
    {
        var positions = processed is { } p ? new Dictionary<int, long> { [0] = p } : new Dictionary<int, long>();

        GateResultsPositions.Passed(new Dictionary<int, long> { [0] = end }, positions).Should().Be(passed);
    }
}
