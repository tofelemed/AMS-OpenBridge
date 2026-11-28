using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.5 - the runner: loop-hour chunks, fill gaps only, flush before the cursor, cancel, resume,
/// VERIFYING against our historian, then LOADED and its run event.</summary>
public class BackfillRunnerTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeRunClock _clock = new();
    private readonly FakeRollup _rollup = new();
    private int _publisherResolved;

    public BackfillRunnerTests()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _sources.History.Points["FIC101"] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 4 * Bf.Hour);
    }

    private BackfillRunner Runner(Func<IBackfillPublisher>? publisher = null) => new(_store, _sources, _registry, _ours,
        new BackfillPreviewer(_ours), publisher ?? (() => { _publisherResolved++; return _publisher; }), _rollup, _clock,
        Bf.Options, NullLogger<BackfillRunner>.Instance);

    private Guid Start(int hours, params string[] loops)
    {
        var run = new NewBackfillRun(Bf.SourceId, loops.Length == 0 ? new[] { "FIC101" } : loops, Bf.FromMs,
            Bf.FromMs + hours * Bf.Hour, BackfillTriggers.Manual, "tester");
        return _store.TryStartAsync(run, default).Result.BackfillId!.Value;
    }

    private BackfillRunRow Row(Guid id) => _store.Rows.Single(r => r.BackfillId == id);

    /// <summary>The historian writer: whatever Kafka acknowledged lands in our historian.</summary>
    private void WriterLandsDeliveredSamples() =>
        _clock.OnDelay = _ => _ours.Add("FIC101", _publisher.Delivered.Select(t => t.EventTsMs));

    private List<long> ExpectedTuples(long from, long to) => BackfillJoiner.Join(Bf.Loop("FIC101"), "",
        _sources.History.Points["FIC101"], from, to, new Traverse.IngestionService.Models.LoopIngestConfig().Resolve(), "x")
        .Select(t => t.EventTsMs).ToList();

    [Fact]
    public async Task Run_loads_every_missing_sample_marked_historical_with_its_backfill_id()
    {
        var id = Start(2);
        WriterLandsDeliveredSamples();

        (await Runner().RunOnceAsync(default)).Should().BeTrue();

        _publisher.Delivered.Should().HaveCount(1440);
        _publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(ExpectedTuples(Bf.FromMs, Bf.FromMs + 2 * Bf.Hour));
        _publisher.Delivered.Should().OnlyContain(t => t.Historical && t.BackfillId == id.ToString());
        Row(id).State.Should().Be(BackfillStates.Loaded);
        Row(id).PublishedCount.Should().Be(1440);
        Row(id).ReadCount.Should().BeGreaterThan(0);
        Row(id).Preview.Should().Contain("\"loopId\":\"FIC101\"");
    }

    [Fact]
    public async Task Each_hour_reads_seeds_before_its_prior_boundary_and_up_to_one_grid_step_past_it()
    {
        Start(2);
        WriterLandsDeliveredSamples();

        await Runner().RunOnceAsync(default);

        _sources.History.Reads.Should().Equal(
            ("FIC101", Bf.FromMs - 5000 + 1, Bf.FromMs + Bf.Hour + 5000),
            ("FIC101", Bf.FromMs + Bf.Hour - 5000 + 1, Bf.FromMs + 2 * Bf.Hour + 5000));
    }

    [Fact]
    public async Task Timestamps_already_in_our_historian_are_not_published()
    {
        var id = Start(2);
        var all = ExpectedTuples(Bf.FromMs, Bf.FromMs + 2 * Bf.Hour);
        var held = all.Where((_, i) => i % 3 == 0).ToList();
        _ours.Add("FIC101", held);
        WriterLandsDeliveredSamples();

        await Runner().RunOnceAsync(default);

        _publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(all.Except(held));
        Row(id).SkippedCount.Should().Be(held.Count);
        Row(id).PublishedCount.Should().Be(all.Count - held.Count);
    }

    [Fact]
    public async Task An_hour_we_already_hold_in_full_is_not_read_from_the_OT_side()
    {
        var id = Start(2);
        _ours.Add("FIC101", ExpectedTuples(Bf.FromMs, Bf.FromMs + Bf.Hour));
        WriterLandsDeliveredSamples();

        await Runner().RunOnceAsync(default);

        _sources.History.Reads.Should().ContainSingle().Which.To.Should().Be(Bf.FromMs + 2 * Bf.Hour + 5000);
        _publisher.Delivered.Should().HaveCount(720);
        Row(id).SkippedCount.Should().Be(720, "the samples of an hour we hold in full count as already here");
    }

    [Fact]
    public async Task Flush_comes_before_every_cursor_move()
    {
        var id = Start(3);
        var cursors = new List<string>();
        _publisher.AfterFlush = _ => cursors.Add(Row(id).Cursor);
        WriterLandsDeliveredSamples();

        await Runner().RunOnceAsync(default);

        _publisher.Flushes.Should().Be(4, "one drain at run start, then one flush per hour");
        // At each hour's flush the cursor still points at the hour before the one just flushed.
        cursors.Skip(1).Should().Equal("{}", $"{{\"FIC101\":{Bf.FromMs}}}", $"{{\"FIC101\":{Bf.FromMs + Bf.Hour}}}");
        Row(id).Cursor.Should().Be($"{{\"FIC101\":{Bf.FromMs + 2 * Bf.Hour}}}");
    }

    [Fact]
    public async Task Flush_failure_fails_the_run_and_keeps_the_cursor()
    {
        var id = Start(3);
        _publisher.FailFlushAt = 2; // hour 2 (flush 0 is the run-start drain)

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Failed);
        Row(id).Error.Should().Contain("not delivered to Kafka");
        Row(id).Cursor.Should().Be($"{{\"FIC101\":{Bf.FromMs}}}");
        Row(id).PublishedCount.Should().Be(720);
        Row(id).FinishedAt.Should().NotBeNull();
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task A_later_start_of_the_same_range_resumes_from_the_cursor()
    {
        var failed = Start(3);
        _publisher.FailFlushAt = 2;
        await Runner().RunOnceAsync(default);
        _publisher.FailFlushAt = null;
        _sources.History.Reads.Clear();
        WriterLandsDeliveredSamples();

        var again = Start(3);
        await Runner().RunOnceAsync(default);

        again.Should().NotBe(failed);
        _sources.History.Reads.Select(r => r.From).Should().Equal(
            Bf.FromMs + Bf.Hour - 5000 + 1, Bf.FromMs + 2 * Bf.Hour - 5000 + 1);
        _publisher.Delivered.Select(t => t.EventTsMs).Should().OnlyHaveUniqueItems()
            .And.Equal(ExpectedTuples(Bf.FromMs, Bf.FromMs + 3 * Bf.Hour));
        Row(again).State.Should().Be(BackfillStates.Loaded);
        Row(again).PublishedCount.Should().Be(3 * 720);
    }

    [Fact]
    public async Task Resume_after_restart_continues_after_cursor_without_duplicates()
    {
        var id = Start(3);
        using var stop = new CancellationTokenSource();
        _publisher.AfterFlush = i => { if (i == 1) stop.Cancel(); }; // the host stops right after hour 1 is acknowledged

        var first = () => Runner().RunOnceAsync(stop.Token);
        await first.Should().ThrowAsync<OperationCanceledException>();
        Row(id).State.Should().Be(BackfillStates.Loading);
        Row(id).Cursor.Should().Be($"{{\"FIC101\":{Bf.FromMs}}}");

        _publisher.AfterFlush = null;
        _sources.History.Reads.Clear();
        WriterLandsDeliveredSamples();
        await Runner().RunOnceAsync(default); // a new process

        _sources.History.Reads.Should().NotContain(r => r.From < Bf.FromMs + Bf.Hour - 5000);
        _publisher.Delivered.Select(t => t.EventTsMs).Should().OnlyHaveUniqueItems()
            .And.Equal(ExpectedTuples(Bf.FromMs, Bf.FromMs + 3 * Bf.Hour));
        Row(id).State.Should().Be(BackfillStates.Loaded);
    }

    [Fact]
    public async Task Cancel_stops_after_current_hour()
    {
        var id = Start(3);
        _publisher.OnPublish = _ => _store.TryCancel(id);

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Cancelled);
        _publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(ExpectedTuples(Bf.FromMs, Bf.FromMs + Bf.Hour));
        Row(id).Cursor.Should().Be($"{{\"FIC101\":{Bf.FromMs}}}");
        _publisher.Events.Should().BeEmpty();
        (await Runner().RunOnceAsync(default)).Should().BeFalse("a cancelled run is never picked up again");
    }

    [Fact]
    public async Task Run_reaches_LOADED_only_after_historian_counts_match()
    {
        var id = Start(2);
        var statesWhileWaiting = new List<string>();
        _clock.OnDelay = n =>
        {
            statesWhileWaiting.Add(Row(id).State);
            if (n == 3) _ours.Add("FIC101", _publisher.Delivered.Select(t => t.EventTsMs)); // the writer catches up
        };
        var historianHeldAllAtEvent = false;
        string? stateAtEvent = null;
        _publisher.OnEvent = _ =>
        {
            historianHeldAllAtEvent = _ours.Held["FIC101"].Count == 1440;
            stateAtEvent = Row(id).State;
        };

        await Runner().RunOnceAsync(default);

        statesWhileWaiting.Should().Equal(BackfillStates.Verifying, BackfillStates.Verifying, BackfillStates.Verifying);
        Row(id).State.Should().Be(BackfillStates.Loaded);
        Row(id).FinishedAt.Should().BeNull("LOADED is not an end state");
        historianHeldAllAtEvent.Should().BeTrue();
        stateAtEvent.Should().Be(BackfillStates.Verifying, "the event is published before the state becomes LOADED");
        _rollup.Calls.Should().Equal(("FIC101", Bf.FromMs, Bf.FromMs + 2 * Bf.Hour));
        var evt = _publisher.Events.Should().ContainSingle().Subject;
        evt.Should().BeEquivalentTo(new
        {
            BackfillId = id, State = "LOADED", FromMs = Bf.FromMs, ToMs = Bf.FromMs + 2 * Bf.Hour, Mode = "RECALCULATE_ALL",
            Published = 1440L, Origin = "ingestion",
        });
        evt.LoopIds.Should().Equal("FIC101");
    }

    [Fact]
    public async Task Verify_waits_for_the_count_of_each_hour_not_just_the_total()
    {
        var id = Start(2);
        // Extra samples in hour 1 must not stand in for the missing hour 2.
        _clock.OnDelay = _ => _ours.Add("FIC101", _publisher.Delivered.Select(t => t.EventTsMs)
            .Where(t => t < Bf.FromMs + Bf.Hour).Concat(Enumerable.Range(0, 800).Select(i => Bf.FromMs + 2 + i * 4000L)));

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Failed);
    }

    [Fact]
    public async Task Verify_times_out_as_FAILED_with_reason()
    {
        var id = Start(1);

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Failed);
        Row(id).Error.Should().Be("historian did not confirm the load");
        (_clock.UtcNow - Bf.Now).Should().BeCloseTo(TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(10));
        _publisher.Events.Should().BeEmpty();
        _rollup.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Publisher_is_resolved_at_run_start_not_at_construction()
    {
        var runner = Runner();
        _publisherResolved.Should().Be(0);
        (await runner.RunOnceAsync(default)).Should().BeFalse();
        _publisherResolved.Should().Be(0);

        Start(1);
        WriterLandsDeliveredSamples();
        await runner.RunOnceAsync(default);
        _publisherResolved.Should().Be(1);
    }

    [Fact]
    public async Task A_publisher_that_cannot_be_built_fails_the_run_with_its_reason()
    {
        var id = Start(1);

        await Runner(() => throw new InvalidOperationException("Kafka:BootstrapServers is not set; backfill cannot publish."))
            .RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Failed);
        Row(id).Error.Should().Contain("Kafka:BootstrapServers");
    }

    [Fact]
    public async Task Skipped_loops_are_not_loaded_and_the_event_lists_the_loaded_ones()
    {
        _registry.Loops.Add(Bf.Loop("FIC102", active: false));
        var id = Start(1, "FIC101", "FIC102");
        WriterLandsDeliveredSamples();

        await Runner().RunOnceAsync(default);

        _publisher.Delivered.Should().OnlyContain(t => t.LoopId == "FIC101");
        _publisher.Events.Single().LoopIds.Should().Equal("FIC101");
        Row(id).Preview.Should().Contain(BackfillPreviewer.RetiredLoop);
    }

    [Fact]
    public async Task A_run_with_no_loadable_loop_fails()
    {
        var id = Start(1, "NOPE9");

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Failed);
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Delivery_error_fails_the_run_and_the_next_start_of_the_same_request_resumes()
    {
        var failed = Start(3);
        _publisher.FailDeliveryAt = 800; // inside hour 2: the error latches and the next publish throws

        await Runner().RunOnceAsync(default);

        Row(failed).State.Should().Be(BackfillStates.Failed);
        Row(failed).Error.Should().Contain("not delivered");
        Row(failed).Cursor.Should().Be($"{{\"FIC101\":{Bf.FromMs}}}");

        _publisher.FailDeliveryAt = null;
        _sources.History.Reads.Clear();
        WriterLandsDeliveredSamples();
        var again = Start(3);
        await Runner().RunOnceAsync(default);

        Row(again).State.Should().Be(BackfillStates.Loaded);
        _sources.History.Reads.Select(r => r.From).Should().Equal(
            Bf.FromMs + Bf.Hour - 5000 + 1, Bf.FromMs + 2 * Bf.Hour - 5000 + 1);
        _publisher.Delivered.Select(t => t.EventTsMs).Should().OnlyHaveUniqueItems()
            .And.Equal(ExpectedTuples(Bf.FromMs, Bf.FromMs + 3 * Bf.Hour));
    }

    [Fact]
    public async Task A_delivery_error_reported_after_a_run_ended_does_not_fail_the_next_run()
    {
        var id = Start(2);
        _publisher.Latch("late report of a sample queued by an earlier run");
        WriterLandsDeliveredSamples();

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Loaded);
        Row(id).Error.Should().BeNull();
    }

    [Fact]
    public async Task Crash_between_announcing_and_LOADED_ends_LOADED_after_restart_with_the_event_again()
    {
        var id = Start(2);
        WriterLandsDeliveredSamples();
        using var stop = new CancellationTokenSource();
        _publisher.OnEvent = _ => { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); }; // dies right after the publish

        var first = () => Runner().RunOnceAsync(stop.Token);
        await first.Should().ThrowAsync<OperationCanceledException>();
        Row(id).State.Should().Be(BackfillStates.Verifying);
        _publisher.Events.Should().ContainSingle();

        _publisher.OnEvent = null;
        (await Runner().RunOnceAsync(default)).Should().BeTrue(); // the restart re-verifies and announces again

        Row(id).State.Should().Be(BackfillStates.Loaded);
        _publisher.Events.Should().HaveCount(2).And.OnlyContain(e =>
            e.BackfillId == id && e.State == BackfillStates.Loaded && e.Published == 1440);
        _publisher.Delivered.Should().HaveCount(1440, "nothing is loaded twice");
        (await Runner().RunOnceAsync(default)).Should().BeFalse();
    }

    [Fact]
    public async Task Restart_after_cplm_api_already_answered_does_not_announce_again()
    {
        var id = Start(2);
        WriterLandsDeliveredSamples();
        using var stop = new CancellationTokenSource();
        _publisher.OnEvent = _ => { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); }; // dies right after the publish
        var first = () => Runner().RunOnceAsync(stop.Token);
        await first.Should().ThrowAsync<OperationCanceledException>();

        // While ingestion is down, cplm-api answers the event it received.
        var handler = new BackfillRunEventHandler(_store, NullLogger<BackfillRunEventHandler>.Instance);
        await handler.HandleAsync(new BackfillRunEvent(id, BackfillStates.Recalculating, new[] { "FIC101" }, Bf.FromMs,
            Bf.FromMs + 2 * Bf.Hour, "FILL_GAPS", 1440, "cplm-api", Bf.Now).ToJson(), default);

        _publisher.OnEvent = null;
        (await Runner().RunOnceAsync(default)).Should().BeFalse("the run is no longer the runner's");
        Row(id).State.Should().Be(BackfillStates.Recalculating);
        _publisher.Events.Should().ContainSingle();
    }

    [Fact]
    public async Task A_failed_announcement_fails_the_run_and_a_new_start_announces_again()
    {
        var id = Start(2);
        WriterLandsDeliveredSamples();
        _publisher.FailEvent = new InvalidOperationException("broker down");

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Failed);
        Row(id).Error.Should().Contain("recalculation could not be started");
        _publisher.Events.Should().BeEmpty();

        _publisher.FailEvent = null;
        _sources.History.Reads.Clear();
        var again = Start(2);
        await Runner().RunOnceAsync(default);

        Row(again).State.Should().Be(BackfillStates.Loaded);
        _sources.History.Reads.Should().BeEmpty("every hour was already loaded and is handed over");
        _publisher.Events.Should().ContainSingle().Which.Published.Should().Be(1440);
    }

    // CHG-228 Task 1.7 review I2: the shared verifier treats a read error as "not confirmed yet"; only the deadline fails.
    [Fact]
    public async Task A_historian_read_error_while_verifying_is_retried_until_it_confirms()
    {
        var id = Start(2);
        WriterLandsDeliveredSamples();
        _publisher.AfterFlush = i => { if (i == 2) _ours.CountFaults.Enqueue(new IotDbException("IoTDB HTTP 503: busy")); };

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Loaded);
        _ours.CountFaults.Should().BeEmpty("the error was met in VERIFYING");
    }

    [Fact]
    public async Task Persistent_read_errors_fail_the_run_only_at_the_deadline()
    {
        var id = Start(1);
        _publisher.AfterFlush = i =>
        {
            if (i == 1) for (var k = 0; k < 500; k++) _ours.CountFaults.Enqueue(new IotDbException("IoTDB unreachable"));
        };

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Failed);
        Row(id).Error.Should().Be(BackfillRunner.NotConfirmed);
        (_clock.UtcNow - Bf.Now).Should().BeCloseTo(TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_failed_LOADED_write_leaves_VERIFYING_and_the_next_pass_announces_again()
    {
        var id = Start(2);
        WriterLandsDeliveredSamples();
        var thrown = false;
        _store.TransitionFault = (_, to) =>
        {
            if (to != BackfillStates.Loaded || thrown) return null;
            thrown = true;
            return new TimeoutException("database blip");
        };

        (await Runner().RunOnceAsync(default)).Should().BeFalse("a run left VERIFYING is retried after the poll delay");
        Row(id).State.Should().Be(BackfillStates.Verifying, "the event is out, so the run is not failed");

        (await Runner().RunOnceAsync(default)).Should().BeTrue();
        Row(id).State.Should().Be(BackfillStates.Loaded);
        _publisher.Events.Should().HaveCount(2).And.OnlyContain(e => e.BackfillId == id);
    }
}
