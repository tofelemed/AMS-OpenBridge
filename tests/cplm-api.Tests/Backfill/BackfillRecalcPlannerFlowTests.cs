// CHG-233 (data-gap backfill, Task 3.4): what cplm-api does with a backfill run event, and how the monitor follows the
// bounded job - with a fake store, a fake run-event producer and a fake Flink client.
//   LOADED from ingestion -> plan -> RECALCULATING, the first segment submitted (purpose BACKFILL);
//   the monitor polls the job; FINISHED -> the next segment, or (none left) the plant days of the written window ends are
//   invalidated and DONE is published with results_updated / days_updated; a failed job -> FAILED.
using System.IO;
using FluentAssertions;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Kpi;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillRecalcPlannerFlowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static string Loaded(string from = "2026-11-25T10:00Z", string to = "2026-11-28T10:00Z", string at = "2026-11-28T14:05Z",
        string origin = "ingestion", string state = "LOADED") =>
        new BackfillRunEvent(BackfillGuid, state, new[] { "FIC-101" }, Ms(from), Ms(to), "FILL_GAPS", 4321, origin,
            DateTimeOffset.Parse(at)).ToJson();

    /// <summary>One job per deployment segment here (CHG-233 3.4b would split the 3-day range into two 48 h chunks; the
    /// chunked flow is BackfillRecalcChunkTests).</summary>
    private static BackfillRecalcRig Rig(PlantClock? clock = null, BackfillRecalcOptions? settings = null)
    {
        var rig = BackfillRecalcRig.Create(clock, settings: settings ?? BackfillRecalcRig.OneJobPerSegment());
        rig.Store.Loops.Add(Loop("FIC-101"));
        return rig;
    }

    [Fact]
    public async Task Recalculation_targets_only_the_configured_window_kinds()
    {
        var fused = Rig();
        await fused.Consumer.HandleAsync(Loaded(), Now, Ct);
        fused.Flink.Segments.Single().Targets!.Select(t => t.WindowKind).Distinct().Should().BeEquivalentTo(new[] { "12h", "24h" },
            "Cplm:Backfill:WindowKinds defaults to the Fusion job's fuse-window-kinds: no 4 h result exists");

        var only24 = Rig(settings: new BackfillRecalcOptions { WindowKinds = "24h", MaxMarkHoursPerJob = BackfillRecalcRig.WholeRangeHours });
        only24.Store.Stored.Add(new StoredGateWindow("FIC-101", "12h", Ms("2026-11-26T12:00Z"), Incomplete: true));
        await only24.Consumer.HandleAsync(Loaded(), Now, Ct);
        only24.Flink.Segments.Single().Targets!.Should().OnlyContain(t => t.WindowKind == "24h", "the setting is honoured");
    }

    [Fact]
    public async Task Same_event_twice_submits_once()
    {
        var rig = Rig();

        (await rig.Consumer.HandleAsync(Loaded(), Now, Ct)).Should().Be(BackfillRunEventOutcome.Started);
        (await rig.Consumer.HandleAsync(Loaded(), Now.AddMinutes(1), Ct)).Should().Be(BackfillRunEventOutcome.AlreadyStarted);

        rig.Flink.Submitted.Should().Equal(new[] { (0, 0) }, "a redelivered LOADED event finds the run it already started");
        var e = rig.Published.Events.Should().ContainSingle().Subject;
        e.State.Should().Be("RECALCULATING");
        e.Origin.Should().Be("cplm-api");
        (e.BackfillId, e.FromMs, e.ToMs, e.Mode, e.Published).Should().Be((BackfillGuid, Ms("2026-11-25T10:00Z"), Ms("2026-11-28T10:00Z"), "FILL_GAPS", 4321L));
        e.LoopIds.Should().Equal("FIC-101");
        e.ResultsUpdated.Should().BeNull();
        e.DaysUpdated.Should().BeNull();
    }

    [Fact]
    public async Task Only_loaded_events_from_ingestion_start_a_recalculation()
    {
        var rig = Rig();

        (await rig.Consumer.HandleAsync(Loaded(origin: "cplm-api"), Now, Ct)).Should().Be(BackfillRunEventOutcome.Ignored, "its own events");
        (await rig.Consumer.HandleAsync(Loaded(state: "LOADING"), Now, Ct)).Should().Be(BackfillRunEventOutcome.Ignored);
        (await rig.Consumer.HandleAsync(Loaded(state: "DONE"), Now, Ct)).Should().Be(BackfillRunEventOutcome.Ignored);
        (await rig.Consumer.HandleAsync("{not json", Now, Ct)).Should().Be(BackfillRunEventOutcome.Ignored);
        (await rig.Consumer.HandleAsync("""{"state":"LOADED","origin":"ingestion"}""", Now, Ct)).Should().Be(BackfillRunEventOutcome.Ignored, "no backfill id");

        rig.Flink.Submitted.Should().BeEmpty();
        rig.Published.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Historian_only_run_ends_done_without_a_job()
    {
        var rig = Rig();

        (await rig.Consumer.HandleAsync(Loaded("2026-11-14T10:00Z", "2026-11-15T10:00Z"), Now, Ct))
            .Should().Be(BackfillRunEventOutcome.DoneWithoutJob);

        rig.Flink.Submitted.Should().BeEmpty();
        var e = rig.Published.Events.Should().ContainSingle().Subject;
        (e.State, e.Origin, e.ResultsUpdated, e.DaysUpdated).Should().Be(("DONE", "cplm-api", 0L, 0L));
        e.Error.Should().Be("results too old to recalculate");
    }

    [Fact]
    public async Task Nothing_missing_ends_done_without_a_job()
    {
        var rig = Rig();
        foreach (var kind in BackfillRecalcPlanner.DefaultWindowKinds)
            for (var m = Ms("2026-11-27T07:15Z"); m <= Ms("2026-11-27T20:00Z"); m += BackfillRecalcPlanner.MarkMs)
                rig.Store.Stored.Add(new StoredGateWindow("FIC-101", kind, m, Incomplete: false));

        (await rig.Consumer.HandleAsync(Loaded("2026-11-27T07:00Z", "2026-11-27T08:00Z", "2026-11-27T20:05Z"), Now, Ct))
            .Should().Be(BackfillRunEventOutcome.DoneWithoutJob);

        rig.Flink.Submitted.Should().BeEmpty();
        var e = rig.Published.Events.Should().ContainSingle().Subject;
        (e.State, e.ResultsUpdated, e.DaysUpdated, e.Error).Should().Be(("DONE", 0L, 0L, (string?)null));
    }

    [Fact]
    public async Task Submission_refused_by_flink_publishes_failed_and_closes_the_run()
    {
        var rig = Rig();
        rig.Flink.FailSubmit = new InvalidOperationException("Flink rejected the recompute submission (500): no slots");

        (await rig.Consumer.HandleAsync(Loaded(), Now, Ct)).Should().Be(BackfillRunEventOutcome.Failed);

        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING", "FAILED");
        rig.Published.Events[1].Error.Should().Be("The recalculation could not be started.", "the panel shows no backend detail (it is logged)");
        rig.Published.Events[1].ResultsUpdated.Should().BeNull("the counts are sent on DONE only");
        rig.Store.Closed.Should().Contain(BackfillGuid, "the monitor must not report the run a second time");
    }

    [Fact]
    public async Task Database_failure_is_retried_not_reported_failed()
    {
        var rig = Rig();
        rig.Flink.FailSubmit = new IOException("connection reset");

        var act = () => rig.Consumer.HandleAsync(Loaded(), Now, Ct);

        await act.Should().ThrowAsync<IOException>("the consumer keeps the event and reads it again");
        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING");
        rig.Store.Closed.Should().BeEmpty();
    }

    [Fact]
    public async Task Finished_job_invalidates_touched_plant_days()
    {
        // the days come from the PLANNED target window ends (25 Nov 10:15 .. 28 Nov 13:30 UTC = 13:45 .. 17:00 in Iran, plant
        // day starting 06:00: days 25-28 Nov); the count comes from the rows stored with the run's id
        var rig = Rig(PlantClock.Parse("IR").WithDayStart("06:00"));
        await rig.Consumer.HandleAsync(Loaded(), Now, Ct);
        var run = rig.Store.Runs.Single();
        rig.Store.Updated.Add(new UpdatedGateWindow(run.AnalysisRunId, Ms("2026-11-27T02:00Z"), 3));
        rig.Store.Updated.Add(new UpdatedGateWindow(run.AnalysisRunId, Ms("2026-11-27T03:00Z"), 2));

        (await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(0, "the job is still running");
        rig.Store.Invalidated.Should().BeEmpty();

        rig.Flink.JobStates["job-0"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddSeconds(60), Ct)).Should().Be(1);

        rig.Store.Invalidated.Should().Equal(
            (new DateOnly(2026, 11, 25), run.AnalysisRunId), (new DateOnly(2026, 11, 26), run.AnalysisRunId),
            (new DateOnly(2026, 11, 27), run.AnalysisRunId), (new DateOnly(2026, 11, 28), run.AnalysisRunId));
        var done = rig.Published.Events.Last();
        (done.State, done.Origin, done.ResultsUpdated, done.DaysUpdated, done.Error).Should().Be(("DONE", "cplm-api", 5L, 4L, (string?)null));
        done.LoopIds.Should().Equal("FIC-101");
        rig.Store.Runs.Single().State.Should().Be("FINISHED");
        rig.Store.Closed.Should().Contain(BackfillGuid);
        (await rig.Monitor.TickAsync(Now.AddSeconds(90), Ct)).Should().Be(0, "a closed run is not reported again");
        rig.Published.Events.Count(e => e.State == "DONE").Should().Be(1);
    }

    [Fact]
    public async Task Next_segment_is_submitted_after_the_previous_one_finishes()
    {
        var rig = Rig();
        rig.Store.Bundles = new BackfillBundleHistory(new[]
        {
            new BackfillDeployment("hash-a", "hdpe", "SITE", "", false, Ms("2026-11-01T00:00Z")),
            new BackfillDeployment("hash-b", "hdpe", "SITE", "", false, Ms("2026-11-26T03:07Z")),
        }, _ => "{}");

        await rig.Consumer.HandleAsync(Loaded(), Now, Ct);
        rig.Flink.Submitted.Should().Equal(new[] { (0, 0) }, "one bounded job at a time");

        rig.Flink.JobStates["job-0"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(0);
        rig.Flink.Submitted.Should().Equal((0, 0), (1, 0));
        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING");

        rig.Flink.JobStates["job-1"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddSeconds(60), Ct)).Should().Be(1);
        rig.Published.Events.Select(e => e.State).Should().Equal("RECALCULATING", "DONE");
        rig.Flink.Submitted.Should().Equal((0, 0), (1, 0));
    }

    [Fact]
    public async Task Failed_job_publishes_failed_and_still_invalidates_its_planned_days()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(), Now, Ct);
        rig.Flink.JobStates["job-0"] = "FAILED";

        (await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct)).Should().Be(1);

        var failed = rig.Published.Events.Last();
        (failed.State, failed.ResultsUpdated, failed.DaysUpdated).Should().Be(("FAILED", (long?)null, (long?)null));
        failed.Error.Should().Be("The recalculation did not finish.");
        rig.Store.Invalidated.Select(d => d.Day).Should().Equal(new DateOnly(2026, 11, 25), new DateOnly(2026, 11, 26),
            new DateOnly(2026, 11, 27), new DateOnly(2026, 11, 28));
        rig.Store.Runs.Single().State.Should().Be("FAILED");
        rig.Store.Closed.Should().Contain(BackfillGuid);
    }

    [Fact]
    public async Task Run_never_handed_to_flink_fails_after_half_an_hour()
    {
        var rig = Rig();
        var info = Info("2026-11-25T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z");
        var run = new BackfillRunRow(Guid.NewGuid(), "CREATED", null, Now, null, 0, Ms("2026-11-25T10:15Z"), Ms("2026-11-28T14:00Z"), info);
        rig.Store.Runs.Add(run);

        (await rig.Monitor.TickAsync(Now.AddMinutes(10), Ct)).Should().Be(0, "the jar upload and the submission can take minutes");
        (await rig.Monitor.TickAsync(Now.AddMinutes(31), Ct)).Should().Be(1);

        rig.Store.Runs.Single().State.Should().Be("SUBMIT_FAILED");
        rig.Published.Events.Single().State.Should().Be("FAILED");
    }

    [Fact]
    public void Run_manifest_reads_back_as_written()
    {
        var info = Info("2026-11-25T10:00Z", "2026-11-28T10:00Z", "2026-11-28T14:05Z", "RECALCULATE_ALL", "FIC-101", "FIC-102");
        var plan = BackfillRecalcPlanner.Plan(info, new[] { Loop("FIC-101"), Loop("FIC-102") }, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(),
            maxMarkHoursPerJob: BackfillRecalcRig.WholeRangeHours);   // one job (a chunk's round trip: BackfillRecalcChunkTests)
        var manifest = System.Text.Json.JsonSerializer.Serialize(CplmRecomputeService.BackfillManifest(plan, plan.Segments[0]));
        var id = Guid.NewGuid();

        var row = BackfillRecalcStore.ParseRun(id, "SUBMITTED", "job-9", new DateTime(2026, 11, 28, 14, 6, 0, DateTimeKind.Utc), null, manifest);

        row.Should().NotBeNull();
        (row!.AnalysisRunId, row.State, row.FlinkJobId, row.Segment, row.FirstMarkMs, row.LastMarkMs)
            .Should().Be((id, "SUBMITTED", "job-9", 0, plan.FirstMarkMs, plan.LastMarkMs));
        row.Info.Should().BeEquivalentTo(info, "the monitor plans the next segment and reports from the stored run alone");
        row.TargetEnds.Should().Equal(BackfillRecalcPlanner.TargetEnds(plan.Segments[0]), "the days to invalidate are the planned ones");
        row.TargetEnds.Should().Equal(new BackfillEndRange(plan.FirstMarkMs, Ms("2026-11-28T13:30Z")));
        System.Text.Json.JsonDocument.Parse(manifest).RootElement.GetProperty("mode").GetString().Should().Be("RECALCULATE_ALL",
            "the result consumer reads the run mode from analysis_run.manifest->>'mode'");
    }
}
