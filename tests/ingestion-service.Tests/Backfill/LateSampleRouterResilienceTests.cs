using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.7 review fixes - the late-sample router under cancellation, read errors, a lost delivery,
/// a full DLQ backlog, a failed recovery scan and a planned stop.</summary>
[Collection("late-samples")]
public class LateSampleRouterResilienceTests
{
    private const long Min = LateRig.Min;
    private static readonly long T = LateRig.T;
    private readonly LateRig _r = new();

    /// <summary>A run with one flushed burst of FIC101, written by the historian writer, ready to close at 10 min.</summary>
    private async Task<(LateSampleRouter Router, Guid Id)> FlushedRun()
    {
        _r.SeedRow(T - 5000);
        var router = _r.Router();
        LateRig.Offer(router, LateRig.Burst(T, T + Min));
        await _r.At(router, TimeSpan.Zero);
        await _r.At(router, TimeSpan.FromSeconds(60));
        _r.Ours.Add("FIC101", _r.Publisher.Delivered.Select(t => t.EventTsMs));
        return (router, _r.LateRuns().Single().BackfillId);
    }

    [Fact]
    public async Task A_cancelled_flush_still_saves_the_range_hours_and_count_of_what_was_published()
    {
        _r.SeedRow(T - 5 * Min);
        _r.SeedRow(T - 5 * Min, loopId: "FIC102");
        var router = _r.Router();
        LateRig.Offer(router, LateRig.Burst(T + 10 * Min, T + 11 * Min));   // opens the run: FIC101 from T + 10 min
        await _r.At(router, TimeSpan.Zero);
        var id = _r.LateRuns().Single().BackfillId;
        LateRig.Offer(router, LateRig.Burst(T, T + Min));                  // widens FIC101 back to T
        LateRig.Offer(router, LateRig.Burst(T, T + Min), "FIC102");        // flushed after FIC101
        using var stop = new CancellationTokenSource();
        _r.Publisher.OnPublish = t =>
        {
            if (t.LoopId != "FIC102") return;
            stop.Cancel();                                                  // a deploy stops the host mid-pass
            stop.Token.ThrowIfCancellationRequested();
        };
        _r.Clock.UtcNow = Bf.Now + TimeSpan.FromSeconds(60);

        await FluentActions.Awaiting(() => router.PumpAsync(stop.Token)).Should().ThrowAsync<OperationCanceledException>();

        var fic101 = _r.Publisher.Delivered.Where(t => t.LoopId == "FIC101").ToList();
        fic101.Should().NotBeEmpty();
        var row = _r.Row(id);
        row.PublishedCount.Should().Be(fic101.Count, "Kafka acknowledged FIC101 before the cancel");
        row.FromMs.Should().Be(T + 1000, "the range covers the earlier samples Kafka already holds");
        _r.Store.Hours.Should().ContainSingle(h => h.BackfillId == id && h.LoopId == "FIC101")
            .Which.Published.Should().Be(fic101.Count);
        router.Pending("FIC102").Should().Be(LateRig.Burst(T, T + Min).Count, "FIC102 waits for the next flush");
    }

    [Fact]
    public async Task A_historian_error_while_verifying_a_late_run_is_retried_not_failed()
    {
        var (router, id) = await FlushedRun();
        _r.Ours.CountFaults.Enqueue(new IotDbException("IoTDB HTTP 503: busy"));
        _r.Ours.CountFaults.Enqueue(new TaskCanceledException("HTTP timeout"));   // an HttpClient timeout, not a stop

        await _r.At(router, TimeSpan.FromMinutes(10));

        _r.Row(id).State.Should().Be(BackfillStates.Loaded);
        _r.Publisher.Events.Should().ContainSingle();
        _r.Ours.CountFaults.Should().BeEmpty();
    }

    [Fact]
    public async Task A_late_run_whose_announcement_fails_stays_verifying_and_is_announced_at_the_next_scan()
    {
        var (router, id) = await FlushedRun();
        _r.Publisher.FailEvent = new InvalidOperationException("broker down");

        await _r.At(router, TimeSpan.FromMinutes(10));
        _r.Row(id).State.Should().Be(BackfillStates.Verifying);
        _r.Row(id).Error.Should().BeNull();

        _r.Publisher.FailEvent = null;
        await _r.At(router, TimeSpan.FromMinutes(11));

        _r.Row(id).State.Should().Be(BackfillStates.Loaded);
        _r.Publisher.Events.Should().ContainSingle();
    }

    [Fact]
    public async Task A_late_run_that_still_cannot_announce_after_the_deadline_fails()
    {
        var (router, id) = await FlushedRun();
        _r.Publisher.FailEvent = new InvalidOperationException("broker down");

        await _r.At(router, TimeSpan.FromMinutes(10));
        await _r.At(router, TimeSpan.FromMinutes(24));
        _r.Row(id).State.Should().Be(BackfillStates.Verifying, "still inside the 15-minute deadline");
        await _r.At(router, TimeSpan.FromMinutes(26));

        _r.Row(id).State.Should().Be(BackfillStates.Failed);
        _r.Row(id).Error.Should().Contain("recalculation could not be started");
    }

    [Fact]
    public async Task A_failed_LOADED_write_after_the_announcement_is_announced_again_by_the_next_scan()
    {
        var (router, id) = await FlushedRun();
        var thrown = false;
        _r.Store.TransitionFault = (_, to) =>
        {
            if (to != BackfillStates.Loaded || thrown) return null;
            thrown = true;
            return new TimeoutException("database blip");
        };

        await _r.At(router, TimeSpan.FromMinutes(10));
        _r.Row(id).State.Should().Be(BackfillStates.Verifying, "the event is out, so the run is not failed");
        _r.Publisher.Events.Should().ContainSingle();

        await _r.At(router, TimeSpan.FromMinutes(11));

        _r.Row(id).State.Should().Be(BackfillStates.Loaded);
        _r.Publisher.Events.Should().HaveCount(2).And.OnlyContain(e => e.BackfillId == id);
    }

    [Fact]
    public async Task The_DLQ_backlog_is_bounded_and_samples_beyond_it_are_only_counted()
    {
        var router = _r.Router(maxBuffered: 1);
        var full = IngestionMetrics.LateSampleCount(LateOutcomes.BufferFull);
        var n = LateSampleBuffer.MaxEvictedWaiting + 6;

        LateRig.Offer(router, Enumerable.Range(0, n).Select(k => new OtParameterPoint("PV", T + k * 1000L, k, null, "GOOD")));
        await _r.At(router, TimeSpan.Zero);

        IngestionMetrics.LateSampleCount(LateOutcomes.BufferFull).Should().Be(full + n - 1);
        _r.Dlq.Records.Should().HaveCount(LateSampleBuffer.MaxEvictedWaiting)
            .And.OnlyContain(x => x.Record.Reason == DlqReasons.LateBufferFull);
        router.Pending("FIC101").Should().Be(1);
    }

    [Fact]
    public async Task A_failed_recovery_scan_does_not_hold_up_the_pass()
    {
        _r.SeedRow(T - 5000);
        _r.Store.ActiveRunsFault = new TimeoutException("database blip");
        var router = _r.Router();
        LateRig.Offer(router, LateRig.Burst(T, T + Min));

        await _r.At(router, TimeSpan.Zero);

        _r.LateRuns().Should().ContainSingle().Which.State.Should().Be(BackfillStates.Loading);
    }

    [Fact]
    public async Task A_lost_delivery_ends_the_pass_and_every_waiting_loop_waits_for_the_next_flush()
    {
        _r.SeedRow(T - 5000);
        _r.SeedRow(T - 5000, loopId: "FIC102");
        var router = _r.Router();
        var burst = LateRig.Burst(T, T + Min);
        LateRig.Offer(router, burst);
        LateRig.Offer(router, burst, "FIC102");
        await _r.At(router, TimeSpan.Zero);
        _r.Publisher.FailFlushAt = 0;

        await _r.At(router, TimeSpan.FromSeconds(60));
        _r.Ours.SeedCalls.Select(c => c.Loop).Should().Equal(new[] { "FIC101" }, "the pass ends at the first lost delivery");
        router.Pending("FIC101").Should().Be(burst.Count);
        router.Pending("FIC102").Should().Be(burst.Count);

        await _r.At(router, TimeSpan.FromSeconds(120));
        _r.Publisher.Delivered.Select(t => t.LoopId).Distinct().Should().BeEquivalentTo("FIC101", "FIC102");
    }

    [Fact]
    public async Task A_planned_stop_flushes_the_open_run_once_and_saves_it()
    {
        _r.SeedRow(T - 5000);
        var router = _r.Router();
        var points = LateRig.Burst(T, T + Min);
        LateRig.Offer(router, points);

        await router.StartAsync(default);   // the first pass opens the run; the flush is not due yet
        router.OpenRunId.Should().NotBeNull();
        _r.Publisher.Delivered.Should().BeEmpty();
        await router.StopAsync(default);

        _r.Publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(_r.Expected(points));
        var row = _r.LateRuns().Single();
        row.PublishedCount.Should().Be(_r.Publisher.Delivered.Count);
        row.State.Should().Be(BackfillStates.Loading, "the next start closes it");
        router.Dispose();
    }

    [Fact]
    public async Task A_queued_late_run_left_by_an_earlier_process_is_cancelled()
    {
        var id = (await _r.Store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101" }, T, T + Min,
            BackfillTriggers.LateLive, LateSampleRouter.CreatedBy), default)).BackfillId!.Value;

        await _r.At(_r.Router(), TimeSpan.Zero);

        _r.Row(id).State.Should().Be(BackfillStates.Cancelled);
        _r.Row(id).Error.Should().Be("Stopped before anything was loaded");
    }

    [Fact]
    public async Task A_late_run_that_never_goes_quiet_closes_after_the_maximum_open_time()
    {
        // Controller ruling (review minor 5): LateRouting:MaxOpenMinutes (60) caps a late-run's open time.
        _r.SeedRow(T - 5000);
        var router = _r.Router();
        _r.Clock.OnDelay = _ => _r.Ours.Add("FIC101", _r.Publisher.Delivered.Select(t => t.EventTsMs));
        for (var k = 0; k <= 62; k++)   // one late sample every minute: never 10 quiet minutes
        {
            _r.Clock.UtcNow = Bf.Now + TimeSpan.FromMinutes(k);
            LateRig.Offer(router, LateRig.Burst(T + k * Min, T + k * Min + 5000));
            await _r.At(router, TimeSpan.FromMinutes(k));
        }

        var runs = _r.LateRuns().OrderBy(x => x.CreatedAt).ToList();
        runs.Should().HaveCount(2);
        runs[0].State.Should().Be(BackfillStates.Loaded, "closed at 60 minutes although late messages kept arriving");
        runs[0].ToMs.Should().Be(T + 60 * Min + 1000 + 1, "its last flush took the sample of minute 60");
        _r.Publisher.Events.Should().ContainSingle().Which.BackfillId.Should().Be(runs[0].BackfillId);
        runs[1].State.Should().Be(BackfillStates.Loading, "the next late message opened a new run");
        runs[1].FromMs.Should().Be(T + 61 * Min + 1000);
        new LateRoutingOptions().MaxOpenMinutes.Should().Be(60);
    }

    [Fact]
    public void A_late_run_never_takes_over_an_earlier_run_of_the_same_range()
    {
        var cancelled = new BackfillRunRow { State = BackfillStates.Cancelled };
        NewBackfillRun Run(string trigger) => new(Bf.SourceId, new[] { "FIC101" }, T, T + Min, trigger, "x");

        BackfillStartRule.ResumeFor(Run(BackfillTriggers.LateLive), cancelled).Should().BeNull();
        BackfillStartRule.ResumeFor(Run(BackfillTriggers.Manual), cancelled).Should().BeSameAs(cancelled);
    }
}
