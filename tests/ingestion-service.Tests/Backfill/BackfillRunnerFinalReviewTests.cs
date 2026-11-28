using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>
/// CHG-228 final review: I2 - an AUTO or LATE_LIVE run that published nothing ends DONE "nothing to load" and announces
/// nothing, while a MANUAL run still announces; I4 - transient read errors are retried after 5 s, 30 s and 120 s before
/// the run fails, and a loop-registry error while VERIFYING only means "not confirmed yet".
/// </summary>
public class BackfillRunnerFinalReviewTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeRunClock _clock = new();
    /// <summary>Every wait the runner asked for, in order.</summary>
    private readonly List<TimeSpan> _waits = new();

    public BackfillRunnerFinalReviewTests()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _sources.History.Points["FIC101"] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 4 * Bf.Hour);
        var last = _clock.UtcNow;
        _clock.OnDelay = _ =>
        {
            _waits.Add(_clock.UtcNow - last);
            last = _clock.UtcNow;
            _ours.Add("FIC101", _publisher.Delivered.Select(t => t.EventTsMs));   // the historian writer lands them
        };
    }

    private BackfillRunner Runner() => new(_store, _sources, _registry, _ours, new BackfillPreviewer(_ours), () => _publisher,
        new FakeRollup(), _clock, Bf.Options, NullLogger<BackfillRunner>.Instance);

    private Guid Start(string trigger, int hours = 2) => _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101" },
        Bf.FromMs, Bf.FromMs + hours * Bf.Hour, trigger, "tester"), default).Result.BackfillId!.Value;

    private BackfillRunRow Row(Guid id) => _store.Rows.Single(r => r.BackfillId == id);

    /// <summary>Our historian already holds every sample a backfill of the range would publish.</summary>
    private void OursHoldsEverything(int hours = 2) => _ours.Add("FIC101", BackfillJoiner.Join(Bf.Loop("FIC101"), "",
        _sources.History.Points["FIC101"], Bf.FromMs, Bf.FromMs + hours * Bf.Hour, new LoopIngestConfig().Resolve(), "x")
        .Select(t => t.EventTsMs));

    [Fact]
    public async Task An_auto_run_that_published_nothing_ends_DONE_and_announces_nothing()
    {
        OursHoldsEverything();
        var id = Start(BackfillTriggers.Auto);

        (await Runner().RunOnceAsync(default)).Should().BeTrue();

        Row(id).Should().BeEquivalentTo(new
        {
            State = BackfillStates.Done, Error = BackfillVerifier.NothingToLoad, PublishedCount = 0L,
        });
        Row(id).FinishedAt.Should().NotBeNull();
        _publisher.Events.Should().BeEmpty("no LOADED event, so no recalculation follows");
    }

    [Fact]
    public async Task A_manual_run_that_published_nothing_still_announces_LOADED()
    {
        OursHoldsEverything();
        var id = Start(BackfillTriggers.Manual);

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Loaded);
        _publisher.Events.Should().ContainSingle().Which.Should().BeEquivalentTo(new { State = "LOADED", Published = 0L },
            "a person asked for the recalculation");
    }

    [Fact]
    public async Task A_late_run_of_samples_we_already_hold_ends_DONE_and_announces_nothing()
    {
        var rig = new LateRig();
        rig.SeedRow(LateRig.T - LateRig.Min);
        var points = LateRig.Burst(LateRig.T, LateRig.T + 5 * LateRig.Min);
        rig.Ours.Add("FIC101", rig.Expected(points));   // a gateway re-flush of what we hold
        var router = rig.Router();
        LateRig.Offer(router, points);

        await rig.At(router, TimeSpan.Zero);
        await rig.At(router, TimeSpan.FromSeconds(60));
        await rig.At(router, TimeSpan.FromMinutes(10));

        var run = rig.LateRuns().Should().ContainSingle().Subject;
        run.Should().BeEquivalentTo(new { State = BackfillStates.Done, Error = BackfillVerifier.NothingToLoad, PublishedCount = 0L });
        rig.Publisher.Delivered.Should().BeEmpty();
        rig.Publisher.Events.Should().BeEmpty();
    }

    /// <summary>An earlier run that published samples and then FAILED (for example in VERIFYING, after its data landed).</summary>
    private static void FailedEarlierRun(FakeRunStore store, string loop, long fromMs, long toMs, long published) =>
        store.Rows.Add(new BackfillRunRow
        {
            BackfillId = Guid.NewGuid(), DataSourceId = Bf.SourceId, LoopIds = new[] { loop }, FromMs = fromMs, ToMs = toMs,
            State = BackfillStates.Failed, Trigger = BackfillTriggers.Auto, PublishedCount = published,
            Error = BackfillVerifier.NotConfirmed, CreatedAt = Bf.Now.UtcDateTime.AddHours(-1),
        });

    [Fact]
    public async Task An_empty_auto_run_still_announces_when_a_failed_run_published_into_its_range()
    {
        // Final re-review N1: the earlier run's samples are held, so this run publishes nothing, but nothing recalculated them.
        FailedEarlierRun(_store, "FIC101", Bf.FromMs - Bf.Hour, Bf.FromMs + Bf.Hour, published: 720);
        OursHoldsEverything();
        var id = Start(BackfillTriggers.Auto);

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Loaded);
        _publisher.Events.Should().ContainSingle().Which.Should().BeEquivalentTo(new { BackfillId = id, State = "LOADED", Published = 0L });
    }

    [Theory]
    [InlineData("FIC999", 0, 720L)]    // another loop
    [InlineData("FIC101", -2, 720L)]   // a range that ends where this one starts
    [InlineData("FIC101", -1, 0L)]     // it failed before it published anything
    public async Task A_failed_run_that_did_not_publish_into_this_range_keeps_nothing_to_load(string loop, int startHour,
        long published)
    {
        FailedEarlierRun(_store, loop, Bf.FromMs + startHour * Bf.Hour, Bf.FromMs + (startHour + 2) * Bf.Hour, published);
        OursHoldsEverything();
        var id = Start(BackfillTriggers.Auto);

        await Runner().RunOnceAsync(default);

        Row(id).Should().BeEquivalentTo(new { State = BackfillStates.Done, Error = BackfillVerifier.NothingToLoad });
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task An_empty_late_run_still_announces_when_a_failed_run_published_into_its_range()
    {
        var rig = new LateRig();
        rig.SeedRow(LateRig.T - LateRig.Min);
        var points = LateRig.Burst(LateRig.T, LateRig.T + 5 * LateRig.Min);
        rig.Ours.Add("FIC101", rig.Expected(points));
        FailedEarlierRun(rig.Store, "FIC101", LateRig.T, LateRig.T + Bf.Hour, published: 60);
        var router = rig.Router();
        LateRig.Offer(router, points);

        await rig.At(router, TimeSpan.Zero);
        await rig.At(router, TimeSpan.FromSeconds(60));
        await rig.At(router, TimeSpan.FromMinutes(10));

        rig.LateRuns().Should().ContainSingle().Which.State.Should().Be(BackfillStates.Loaded);
        rig.Publisher.Events.Should().ContainSingle().Which.Published.Should().Be(0);
    }

    [Fact]
    public async Task A_transient_read_error_is_retried_after_5_then_30_seconds()
    {
        var id = Start(BackfillTriggers.Manual);
        _sources.History.ReadFaults.Enqueue(new IotDbException("IoTDB unreachable: connection reset"));
        _sources.History.ReadFaults.Enqueue(new TaskCanceledException("The request was canceled due to the HttpClient.Timeout"));

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Loaded);
        Row(id).PublishedCount.Should().Be(1440, "the hour is read again in full: nothing is lost or doubled");
        _waits.Take(2).Should().Equal(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task A_fourth_transient_failure_fails_the_run_after_5_30_and_120_seconds()
    {
        var id = Start(BackfillTriggers.Auto);
        for (var i = 0; i < 4; i++) _sources.History.ReadFaults.Enqueue(new IotDbException("IoTDB HTTP 503"));

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Failed);
        Row(id).Error.Should().Be("IoTDB HTTP 503");
        _waits.Should().Equal(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120));
        BackfillCursor.FromJson(Row(id).Cursor).Done.Should().BeEmpty("the cursor never moved past the failed hour");
    }

    [Fact]
    public async Task A_refused_statement_fails_the_run_at_once()
    {
        var id = Start(BackfillTriggers.Auto);
        _sources.History.ReadFaults.Enqueue(new IotDbException("IoTDB 401: wrong user name or password"));

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Failed);
        _waits.Should().BeEmpty("only a timeout, a dropped connection or a busy gateway is waited out");
    }

    [Fact]
    public async Task A_registry_error_at_the_start_of_a_load_is_retried()
    {
        var id = Start(BackfillTriggers.Auto);
        _registry.Faults.Enqueue(new HttpRequestException("Connection refused (cplm-api:5000)"));

        await Runner().RunOnceAsync(default);

        Row(id).State.Should().Be(BackfillStates.Loaded);
        _waits.First().Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_registry_error_while_verifying_counts_as_not_confirmed_yet()
    {
        // A loaded run resumed in VERIFYING while cplm-api restarts: the loop list cannot be read for a while.
        var id = Start(BackfillTriggers.Auto);
        await _store.TryTransitionAsync(id, BackfillStates.Queued, BackfillStates.Verifying, null, default);
        await _store.SaveProgressAsync(id, new BackfillProgress(new BackfillCursor(), 720, 720, 0),
            new BackfillRunHour(id, "FIC101", Bf.FromMs, 0, 720), default);
        OursHoldsEverything(1);
        for (var i = 0; i < 3; i++) _registry.Faults.Enqueue(new TaskCanceledException("registry timeout"));
        var states = new List<string>();
        _store.TransitionFault = (_, to) => { states.Add(to); return null; };

        (await Runner().RunOnceAsync(default)).Should().BeTrue();

        Row(id).State.Should().Be(BackfillStates.Loaded);
        states.Should().NotContain(BackfillStates.Failed);
        _registry.Faults.Should().BeEmpty();
        _publisher.Events.Should().ContainSingle().Which.LoopIds.Should().Equal("FIC101");
        _waits.Should().HaveCount(3).And.OnlyContain(w => w == TimeSpan.FromSeconds(Bf.Options.VerifyPollSeconds));
    }

    [Theory]
    [InlineData("IoTDB unreachable: No such host is known", true)]
    [InlineData("IoTDB 301: Current query is time out, please check your statement or modify timeout parameter", true)]
    [InlineData("IoTDB HTTP 502", true)]
    [InlineData("IoTDB HTTP 504", true)]
    [InlineData("IoTDB HTTP 500", false)]
    [InlineData("IoTDB 401: wrong user name or password", false)]
    [InlineData("IoTDB 411: path root.x does not exist", false)]
    public void IoTDB_errors_that_are_worth_trying_again(string message, bool transient)
    {
        TransientReads.IsTransient(new IotDbException(message), default).Should().Be(transient);
    }

    [Fact]
    public void Other_transient_and_permanent_errors()
    {
        TransientReads.IsTransient(new TaskCanceledException("HttpClient.Timeout"), default).Should().BeTrue();
        TransientReads.IsTransient(new TaskCanceledException(), new CancellationToken(true)).Should().BeFalse("a host stop");
        TransientReads.IsTransient(new HttpRequestException("refused"), default).Should().BeTrue();
        TransientReads.IsTransient(new HttpRequestException("busy", null, System.Net.HttpStatusCode.ServiceUnavailable), default)
            .Should().BeTrue();
        TransientReads.IsTransient(new HttpRequestException("no", null, System.Net.HttpStatusCode.Forbidden), default).Should().BeFalse();
        TransientReads.IsTransient(new InvalidOperationException("x", new IOException("reset")), default).Should().BeTrue();
        TransientReads.IsTransient(new OtDeviceUnresolvedException("FIC101", OtDeviceDirectory.NotFound), default).Should().BeFalse();
        TransientReads.IsTransient(new InvalidOperationException("The data source is missing"), default).Should().BeFalse();
    }
}
