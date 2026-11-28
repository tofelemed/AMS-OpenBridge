// CHG-233 final review: the monitor's job time limit (minor b), a DONE that changed nothing (B-I2: no plant day invalidated)
// and the window kinds sent to the job (C-I2, ruling c). Fake store, Kafka and Flink.
//   (b) a bounded job still running Cplm:Backfill:JobTimeoutMinutes (default 180) after its submission is cancelled through
//       the Flink client, its run marked FAILED, FAILED published with a plain error and the next queued backfill started;
//       a cancel Flink refuses leaves everything as it is until a later pass manages it.
using FluentAssertions;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcQueueTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillJobTimeoutTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public void Time_limit_defaults_to_three_hours()
        => new BackfillRecalcOptions().JobTimeoutMinutes.Should().Be(180);

    [Fact]
    public async Task Job_past_the_time_limit_is_cancelled_failed_and_the_next_queued_starts()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z"), Now, Ct);

        (await rig.Monitor.TickAsync(Now.AddMinutes(179), Ct)).Should().Be(0, "under the limit the job keeps running");
        rig.Flink.Cancelled.Should().BeEmpty();

        (await rig.Monitor.TickAsync(Now.AddMinutes(181), Ct)).Should().Be(1);

        rig.Flink.Cancelled.Should().Equal("A:job-0");
        var run = rig.Store.Runs.Single(r => r.Info.BackfillId == A && !r.QueueMarker);
        (run.State, run.Error).Should().Be(("FAILED", BackfillRecalcMonitor.JobTimedOut));
        var failed = rig.Published.Events.Single(e => e.BackfillId == A && e.State == "FAILED");
        failed.Error.Should().Be("The recalculation took too long and was stopped.", "plain text for the backfill panel");
        rig.Store.Closed.Should().Contain(A);
        rig.Flink.Plans.Select(p => p.Info.BackfillId).Should().Equal(new[] { A, B }, "the next queued backfill starts at once");
    }

    [Fact]
    public async Task Cancel_flink_refuses_keeps_the_job_and_is_tried_again()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z"), Now, Ct);
        rig.Flink.RefuseCancel = true;

        (await rig.Monitor.TickAsync(Now.AddMinutes(181), Ct)).Should().Be(0);
        rig.Store.Runs.Single(r => r.Info.BackfillId == A && !r.QueueMarker).State.Should().Be("SUBMITTED", "the job may still hold its slots");
        rig.Published.Events.Should().NotContain(e => e.State == "FAILED");
        rig.Flink.Plans.Select(p => p.Info.BackfillId).Should().Equal(new[] { A }, "B never starts beside a job that may still run");

        rig.Flink.RefuseCancel = false;
        (await rig.Monitor.TickAsync(Now.AddMinutes(182), Ct)).Should().Be(1);
        rig.Flink.Cancelled.Should().Equal("A:job-0");
        rig.Flink.Plans.Select(p => p.Info.BackfillId).Should().Equal(new[] { A, B });
    }

    [Fact]
    public async Task Time_limit_setting_is_honoured()
    {
        var rig = Rig(new BackfillRecalcOptions { JobTimeoutMinutes = 60, MaxMarkHoursPerJob = BackfillRecalcRig.WholeRangeHours });
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);

        (await rig.Monitor.TickAsync(Now.AddMinutes(59), Ct)).Should().Be(0);
        (await rig.Monitor.TickAsync(Now.AddMinutes(61), Ct)).Should().Be(1);
        rig.Flink.Cancelled.Should().Equal("A:job-0");
    }

    [Fact]
    public async Task Done_that_changed_no_row_invalidates_no_plant_day()
    {
        // B-I2: every recalculated row equalled the stored one, so no row carries the run's id - a second run over the same
        // range changes nothing, its KPI days included
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        rig.Flink.JobStates["A:job-0"] = "FINISHED";

        (await rig.Monitor.TickAsync(Now.AddMinutes(1), Ct)).Should().Be(1);

        rig.Store.Invalidated.Should().BeEmpty();
        var done = rig.Published.Events.Last();
        (done.State, done.ResultsUpdated, done.DaysUpdated, done.Error).Should().Be(("DONE", 0L, 0L, (string?)null));
    }

    [Fact]
    public async Task Plan_carries_the_configured_window_kinds_to_the_job()
    {
        var rig = Rig(new BackfillRecalcOptions { WindowKinds = "24h", MaxMarkHoursPerJob = BackfillRecalcRig.WholeRangeHours });
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);

        rig.Flink.Plans.Single().WindowKinds.Should().Equal("24h");
    }

    [Fact]
    public void Job_arguments_name_the_fused_window_kinds()
    {
        // C-I2 / ruling (c): the job emits exactly the kinds cplm-api planned, even when every mark is a target (no --targets-b64)
        var info = Info("2026-11-27T10:00Z", "2026-11-27T12:00Z", "2026-11-28T14:05Z", "RECALCULATE_ALL", "FIC-101");
        var plan = BackfillRecalcPlanner.Plan(info, new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(),
            BackfillRecalcOptions.ParseWindowKinds("24h,4h"), BackfillRecalcRig.WholeRangeHours);   // as the starter passes them
        plan.WindowKinds.Should().Equal("4h", "24h");

        string? Arg(string args, string name)
        {
            var parts = args.Split(' ');
            var i = Array.IndexOf(parts, name);
            return i < 0 ? null : parts[i + 1];
        }
        var withKinds = CplmRecomputeService.BackfillArgs(plan.Segments[0], Guid.NewGuid(), "kafka:9092", null, 2,
            BackfillRecalcModeTests.Clock, plan.WindowKinds);
        Arg(withKinds, "--fuse-window-kinds").Should().Be("4h,24h");
        var defaulted = CplmRecomputeService.BackfillArgs(plan.Segments[0], Guid.NewGuid(), "kafka:9092", null, 2, BackfillRecalcModeTests.Clock);
        Arg(defaulted, "--fuse-window-kinds").Should().Be("12h,24h", "the live Fusion job's default");
    }
}
