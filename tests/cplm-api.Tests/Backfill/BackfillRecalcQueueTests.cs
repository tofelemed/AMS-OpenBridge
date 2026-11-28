// CHG-233 (final review B-I1): ONE bounded recalculation at a time across every backfill. A LOADED event that finds another
// backfill open (its job running, or finished while its rows still drain, or itself queued) is answered with RECALCULATING
// and a persisted queue marker instead of a submission; the monitor starts the oldest queued backfill (by LOADED time) once
// no backfill job is active. The marker is an analysis_run row, so the wait survives a restart. Fake store, Kafka and Flink.
using FluentAssertions;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillRecalcQueueTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;
    internal static readonly Guid A = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    internal static readonly Guid B = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    internal static readonly Guid C = Guid.Parse("cccccccc-0000-4000-8000-000000000003");

    internal static string Loaded(Guid id, string at, string mode = "RECALCULATE_ALL") =>
        new BackfillRunEvent(id, "LOADED", new[] { "FIC-101" }, Ms("2026-11-27T10:00Z"), Ms("2026-11-27T12:00Z"), mode, 100, "ingestion",
            DateTimeOffset.Parse(at)).ToJson();

    /// <summary>One job per backfill (no chunking), each backfill's jobs named apart: A:job-0, B:job-0, ...</summary>
    internal static BackfillRecalcRig Rig(BackfillRecalcOptions? settings = null)
    {
        var rig = BackfillRecalcRig.Create(settings: settings ?? BackfillRecalcRig.OneJobPerSegment());
        rig.Store.Loops.Add(Loop("FIC-101"));
        rig.Flink.JobPrefix = id => id == A ? "A:" : id == B ? "B:" : "C:";
        return rig;
    }

    private static IEnumerable<Guid> SubmittedBackfills(BackfillRecalcRig rig) => rig.Flink.Plans.Select(p => p.Info.BackfillId);

    [Fact]
    public async Task Second_backfill_waits_while_the_first_job_runs()
    {
        var rig = Rig();

        (await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct)).Should().Be(BackfillRunEventOutcome.Started);
        (await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z"), Now, Ct)).Should().Be(BackfillRunEventOutcome.Queued);

        SubmittedBackfills(rig).Should().Equal(new[] { A }, "one bounded job at a time across backfills");
        rig.Published.Events.Select(e => (e.BackfillId, e.State)).Should().Equal((A, "RECALCULATING"), (B, "RECALCULATING"));
        var marker = rig.Store.Marker(B);
        marker.Should().NotBeNull("the wait is persisted on an analysis run");
        (marker!.State, marker.FlinkJobId, marker.Info.Mode).Should().Be(("QUEUED", (string?)null, "RECALCULATE_ALL"));

        (await rig.Monitor.TickAsync(Now.AddMinutes(1), Ct)).Should().Be(0);
        SubmittedBackfills(rig).Should().Equal(new[] { A }, "A's job is still running");
        (await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z"), Now.AddMinutes(2), Ct)).Should().Be(BackfillRunEventOutcome.AlreadyStarted,
            "a redelivered LOADED of a queued backfill finds its marker");
        rig.Store.Runs.Count(r => r.QueueMarker).Should().Be(1);
    }

    [Fact]
    public async Task Queued_backfill_starts_once_the_first_is_done()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z"), Now, Ct);

        rig.Flink.JobStates["A:job-0"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddMinutes(1), Ct)).Should().Be(1, "A is DONE");

        rig.Published.Events.Select(e => (e.BackfillId, e.State)).Should().Equal((A, "RECALCULATING"), (B, "RECALCULATING"), (A, "DONE"));
        SubmittedBackfills(rig).Should().Equal(new[] { A, B }, "B starts in the same pass once A closed");
        rig.Store.Marker(B)!.State.Should().Be("STARTED");
        (await rig.Monitor.TickAsync(Now.AddMinutes(2), Ct)).Should().Be(0);
        SubmittedBackfills(rig).Should().Equal(new[] { A, B }, "B's job runs; nothing else to start");

        rig.Flink.JobStates["B:job-0"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddMinutes(3), Ct)).Should().Be(1);
        rig.Published.Events.Last().Should().Match<BackfillRunEvent>(e => e.BackfillId == B && e.State == "DONE");
        rig.Store.Closed.Should().Contain(new[] { A, B });
    }

    [Fact]
    public async Task Draining_backfill_still_blocks_the_queue()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z"), Now, Ct);
        rig.EndOffsets.EndOffsets = new Dictionary<int, long> { [0] = 500 };   // A's rows lie below offset 500

        rig.Flink.JobStates["A:job-0"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddMinutes(1), Ct)).Should().Be(0, "A's rows are still arriving");
        SubmittedBackfills(rig).Should().Equal(new[] { A }, "A's completion is still draining");

        rig.Positions.Record(0, 499);
        (await rig.Monitor.TickAsync(Now.AddMinutes(2), Ct)).Should().Be(1);
        SubmittedBackfills(rig).Should().Equal(new[] { A, B });
    }

    [Fact]
    public async Task Queue_runs_in_loaded_order()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        // C was LOADED later than B, but its event is read first
        (await rig.Consumer.HandleAsync(Loaded(C, "2026-11-28T14:04Z"), Now, Ct)).Should().Be(BackfillRunEventOutcome.Queued);
        rig.Store.QueueAt = Now.AddSeconds(5);
        (await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:03Z"), Now, Ct)).Should().Be(BackfillRunEventOutcome.Queued);

        rig.Flink.JobStates["A:job-0"] = "FINISHED";
        await rig.Monitor.TickAsync(Now.AddMinutes(1), Ct);
        SubmittedBackfills(rig).Should().Equal(new[] { A, B }, "B was LOADED first");

        rig.Flink.JobStates["B:job-0"] = "FINISHED";
        await rig.Monitor.TickAsync(Now.AddMinutes(2), Ct);
        SubmittedBackfills(rig).Should().Equal(new[] { A, B, C });
    }

    [Fact]
    public async Task Queue_survives_a_restart()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z"), Now, Ct);

        var restarted = rig.Restarted();
        (await restarted.Monitor.TickAsync(Now.AddMinutes(1), Ct)).Should().Be(0);
        SubmittedBackfills(rig).Should().Equal(new[] { A }, "after the restart A's job still runs: B keeps waiting");

        rig.Flink.JobStates["A:job-0"] = "FINISHED";
        (await restarted.Monitor.TickAsync(Now.AddMinutes(2), Ct)).Should().Be(1);
        SubmittedBackfills(rig).Should().Equal(new[] { A, B }, "the marker was read back from the database");
    }

    [Fact]
    public async Task Queued_backfill_with_nothing_left_ends_done_without_a_job()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z", "FILL_GAPS"), Now, Ct);
        // meanwhile every window of B's range was stored complete (A recalculated the same range)
        foreach (var kind in new[] { "12h", "24h" })
            for (var m = Ms("2026-11-27T10:15Z"); m <= Ms("2026-11-28T12:00Z"); m += 15 * 60_000L)
                rig.Store.Stored.Add(new StoredGateWindow("FIC-101", kind, m, Incomplete: false));

        rig.Flink.JobStates["A:job-0"] = "FINISHED";
        (await rig.Monitor.TickAsync(Now.AddMinutes(1), Ct)).Should().Be(2, "A DONE, and B DONE at once");

        SubmittedBackfills(rig).Should().Equal(new[] { A });
        var done = rig.Published.Events.Last();
        (done.BackfillId, done.State, done.ResultsUpdated, done.DaysUpdated).Should().Be((B, "DONE", 0L, 0L));
        rig.Store.Closed.Should().Contain(B);
    }

    [Fact]
    public async Task Queued_backfill_refused_by_flink_fails_and_the_queue_moves_on()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z"), Now, Ct);
        await rig.Consumer.HandleAsync(Loaded(C, "2026-11-28T14:03Z"), Now, Ct);

        rig.Flink.JobStates["A:job-0"] = "FINISHED";
        rig.Flink.FailSubmit = new InvalidOperationException("Flink rejected the recompute submission (500): no slots");
        (await rig.Monitor.TickAsync(Now.AddMinutes(1), Ct)).Should().Be(2, "A DONE, B FAILED");
        rig.Published.Events.Last().Should().Match<BackfillRunEvent>(e => e.BackfillId == B && e.State == "FAILED"
            && e.Error == BackfillRecalcMonitor.NotStarted);

        rig.Flink.FailSubmit = null;
        await rig.Monitor.TickAsync(Now.AddMinutes(2), Ct);
        SubmittedBackfills(rig).Should().Equal(new[] { A, C });
    }

    [Fact]
    public void Busy_and_next_follow_the_open_runs()
    {
        var info = Info("2026-11-27T10:00Z", "2026-11-27T12:00Z", "2026-11-28T14:00Z");
        BackfillRunRow Run(Guid id, bool marker, long planAt) =>
            new(Guid.NewGuid(), marker ? "QUEUED" : "RUNNING", marker ? null : "job", Now, null, marker ? -1 : 0, 0, 0,
                info with { BackfillId = id, PlanAtMs = planAt }) { QueueMarker = marker };

        BackfillRecalcQueue.Busy(Array.Empty<BackfillRunRow>(), A).Should().BeFalse();
        BackfillRecalcQueue.Busy(new[] { Run(A, false, 1) }, A).Should().BeFalse("its own runs never block it");
        BackfillRecalcQueue.Busy(new[] { Run(B, true, 1) }, A).Should().BeTrue("a queued backfill goes first");
        BackfillRecalcQueue.Next(new[] { Run(A, false, 1), Run(B, true, 2) }).Should().BeNull("A's job is active");
        BackfillRecalcQueue.Next(new[] { Run(C, true, 3), Run(B, true, 2) })!.Info.BackfillId.Should().Be(B);
    }
}
