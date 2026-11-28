using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.7 - the late-sample router: per-loop buffer, flush through BackfillJoiner with seeds from
/// our historian, one LATE_LIVE run per burst, closed through the runner's own VERIFYING -> LOADED step.</summary>
[Collection("late-samples")]
public class LateSampleRouterTests
{
    private const long Min = LateRig.Min;
    private static readonly long T = LateRig.T;
    private static readonly RegistryLoop Loop = LateRig.Loop;
    private static readonly LateSource Source = LateRig.Source;

    private readonly LateRig _rig = new();
    private FakeRunStore _store => _rig.Store;
    private FakeHistorian _ours => _rig.Ours;
    private FakePublisher _publisher => _rig.Publisher;
    private FakeRunClock _clock => _rig.Clock;
    private FakeRollup _rollup => _rig.Rollup;
    private FakeDlq _dlq => _rig.Dlq;

    private LateSampleRouter Router(int maxBuffered = 20_000) => _rig.Router(maxBuffered);
    private static List<OtParameterPoint> Burst(long from, long to, params string[] parameters) => LateRig.Burst(from, to, parameters);
    private void SeedRow(long ts, double sp = 41) => _rig.SeedRow(ts, sp);
    private List<long> Expected(List<OtParameterPoint> points) => _rig.Expected(points);
    private static void Offer(LateSampleRouter router, IEnumerable<OtParameterPoint> points) => LateRig.Offer(router, points);
    private List<BackfillRunRow> LateRuns() => _rig.LateRuns();
    private BackfillRunRow Row(Guid id) => _rig.Row(id);
    private Task At(LateSampleRouter router, TimeSpan sinceNow) => _rig.At(router, sinceNow);

    [Fact]
    public async Task Flush_publishes_joined_historical_tuples_and_skips_present_timestamps()
    {
        SeedRow(T - Min);
        var points = Burst(T, T + 10 * Min);
        var expected = Expected(points);
        var held = new[] { expected[3], expected[4] };
        _ours.Add("FIC101", held.Append(T - Min));
        var router = Router();
        Offer(router, points);

        await At(router, TimeSpan.Zero);
        var run = LateRuns().Should().ContainSingle().Subject;
        run.State.Should().Be(BackfillStates.Loading);
        _publisher.Delivered.Should().BeEmpty("nothing is published before the first flush");

        await At(router, TimeSpan.FromSeconds(60));

        _publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(expected.Except(held));
        _publisher.Delivered.Should().OnlyContain(t => t.Historical && t.BackfillId == run.BackfillId.ToString()
                                                       && t.SourceFcs == "FCS0101" && t.Mode == "AUT");
        run = Row(run.BackfillId);
        run.Should().BeEquivalentTo(new
        {
            PublishedCount = (long)expected.Count - 2, SkippedCount = 2L, ReadCount = (long)points.Count,
            FromMs = points[0].TsMs, ToMs = points[^1].TsMs + 1, DataSourceId = Bf.SourceId,
        });
        run.LoopIds.Should().Equal("FIC101");
        _store.Hours.Should().ContainSingle().Which.Should().Be(
            new BackfillRunHour(run.BackfillId, "FIC101", T, HeldBefore: 2, Published: expected.Count - 2));
        router.Pending("FIC101").Should().Be(0);
    }

    [Fact]
    public async Task Seeds_come_from_our_historians_last_row_before_the_earliest_point()
    {
        SeedRow(T - 10 * Min, sp: 1);   // older: not the seed
        SeedRow(T - 30_000);
        var points = Burst(T, T + 2 * Min, "PV");
        points.Reverse();                // a replay can arrive newest first
        var router = Router();
        Offer(router, points);

        await At(router, TimeSpan.Zero);
        await At(router, TimeSpan.FromSeconds(60));

        _ours.SeedCalls.Should().Equal(("FIC101", T + 1000));
        _publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(Expected(points));
        _publisher.Delivered.Should().NotBeEmpty().And.OnlyContain(t => t.Pv == 40 && t.Sp == 41 && t.Op == 29 && t.Mode == "AUT");
    }

    [Fact]
    public async Task Buffer_beyond_limit_sends_oldest_to_DLQ()
    {
        SeedRow(T - Min);
        var ts = Enumerable.Range(0, 5).Select(k => T + 1000 + k * 5000L).ToArray();
        var routed = IngestionMetrics.LateSampleCount(LateOutcomes.Routed);
        var full = IngestionMetrics.LateSampleCount(LateOutcomes.BufferFull);
        var router = Router(maxBuffered: 3);

        Offer(router, new[] { 2, 0, 4, 1, 3 }.Select(k => new OtParameterPoint("PV", ts[k], 50 + k, null, "GOOD")));

        router.Pending("FIC101").Should().Be(3);
        IngestionMetrics.LateSampleCount(LateOutcomes.Routed).Should().Be(routed + 5);
        IngestionMetrics.LateSampleCount(LateOutcomes.BufferFull).Should().Be(full + 2);
        await At(router, TimeSpan.Zero);
        _dlq.Records.Select(r => r.Record.Reason).Should().Equal("LATE_BUFFER_FULL", "LATE_BUFFER_FULL");
        _dlq.Records.Should().OnlyContain(r => r.Key == "FIC101" && r.Record.ConfigId == Bf.SourceId);
        _dlq.Records[0].Record.Payload.Should().Contain($"\"ts\":{ts[0]}");
        _dlq.Records[1].Record.Payload.Should().Contain($"\"ts\":{ts[1]}");

        await At(router, TimeSpan.FromSeconds(60));
        _publisher.Delivered.Select(t => t.Pv).Should().Equal(52, 53, 54);
    }

    [Fact]
    public async Task Quiet_10_min_closes_late_run_as_LOADED_with_min_max_range()
    {
        SeedRow(T - 5000);
        var points = Burst(T, T + 5 * Min);
        var router = Router();
        Offer(router, points);
        string? stateAtEvent = null;
        _publisher.OnEvent = e => stateAtEvent = Row(e.BackfillId).State;
        _clock.OnDelay = _ => _ours.Add("FIC101", _publisher.Delivered.Select(t => t.EventTsMs));   // the writer lags

        await At(router, TimeSpan.Zero);
        await At(router, TimeSpan.FromSeconds(60));
        await At(router, TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        var run = LateRuns().Single();
        run.State.Should().Be(BackfillStates.Loading, "not yet 10 quiet minutes");
        _publisher.Events.Should().BeEmpty();

        await At(router, TimeSpan.FromMinutes(10));

        Row(run.BackfillId).State.Should().Be(BackfillStates.Loaded);
        stateAtEvent.Should().Be(BackfillStates.Verifying, "announced before LOADED, as the runner does");
        var evt = _publisher.Events.Should().ContainSingle().Subject;
        evt.Should().BeEquivalentTo(new
        {
            run.BackfillId, State = "LOADED", FromMs = points.Min(p => p.TsMs), ToMs = points.Max(p => p.TsMs) + 1,
            Mode = "RECALCULATE_ALL", Published = (long)_publisher.Delivered.Count, Origin = "ingestion",
        });
        evt.LoopIds.Should().Equal("FIC101");
        _rollup.Calls.Should().Equal(("FIC101", evt.FromMs, evt.ToMs));
        router.OpenRunId.Should().BeNull("the next late message opens a new run");
    }

    [Fact]
    public async Task Late_run_that_the_historian_never_confirms_fails()
    {
        SeedRow(T - 5000);
        var router = Router();
        Offer(router, Burst(T, T + Min));

        await At(router, TimeSpan.Zero);
        await At(router, TimeSpan.FromSeconds(60));
        await At(router, TimeSpan.FromMinutes(10));

        var run = LateRuns().Single();
        run.State.Should().Be(BackfillStates.Failed);
        run.Error.Should().Be(BackfillVerifier.NotConfirmed);
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task A_burst_opens_one_late_run_at_its_first_message_never_blocked_and_blocking_manual_starts()
    {
        var manual = new NewBackfillRun(Bf.SourceId, new[] { "AIC7" }, T - 4 * Bf.Hour, T - 3 * Bf.Hour,
            BackfillTriggers.Manual, "tester");
        var manualId = (await _store.TryStartAsync(manual, default)).BackfillId!.Value;   // active (QUEUED)
        var router = Router();

        router.Offer(Loop, "FCS0101", new OtParameterPoint("PV", T + 1000, 40, null, "GOOD"), Source);
        await At(router, TimeSpan.Zero);
        router.Offer(Loop, "FCS0101", new OtParameterPoint("PV", T + 6000, 41, null, "GOOD"), Source);
        await At(router, TimeSpan.FromSeconds(5));

        var late = LateRuns().Should().ContainSingle().Subject;
        late.State.Should().Be(BackfillStates.Loading);
        late.CreatedBy.Should().Be(LateSampleRouter.CreatedBy);
        router.OpenRunId.Should().Be(late.BackfillId);
        _store.TryCancel(manualId);
        (await _store.TryStartAsync(manual, default)).Decision.Should().Be(StartDecision.Conflict);
    }

    [Fact]
    public async Task Points_count_as_published_only_after_the_flush_and_a_failed_delivery_is_retried_once()
    {
        SeedRow(T - 5000);
        var points = Burst(T, T + 2 * Min);
        var router = Router();
        Offer(router, points);
        _publisher.FailFlushAt = 0;   // the router's own publisher reports a lost delivery at its first flush
        var countAtFlush = new List<long>();
        await At(router, TimeSpan.Zero);
        var id = LateRuns().Single().BackfillId;
        _publisher.AfterFlush = _ => countAtFlush.Add(Row(id).PublishedCount);

        await At(router, TimeSpan.FromSeconds(60));
        Row(id).PublishedCount.Should().Be(0);
        router.Pending("FIC101").Should().Be(points.Count, "the batch waits for the next flush");
        _publisher.Delivered.Should().BeEmpty();

        await At(router, TimeSpan.FromSeconds(120));

        _publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(Expected(points)).And.OnlyHaveUniqueItems();
        Row(id).PublishedCount.Should().Be(_publisher.Delivered.Count);
        countAtFlush.Should().NotBeEmpty().And.OnlyContain(c => c == 0, "progress is saved after the flush");
        Row(id).State.Should().Be(BackfillStates.Loading);
    }

    [Fact]
    public async Task A_cancelled_late_run_is_never_reopened_and_only_new_late_messages_open_a_new_run()
    {
        // Controller ruling (review minor 6): a cancel stops that run's work, so a manual start can go ahead.
        SeedRow(T - 5000);
        var router = Router();
        Offer(router, Burst(T, T + Min));
        await At(router, TimeSpan.Zero);
        var first = LateRuns().Single().BackfillId;
        _store.TryCancel(first);

        await At(router, TimeSpan.FromSeconds(5));
        router.OpenRunId.Should().BeNull();
        router.Pending("FIC101").Should().Be(0, "the cancelled run's waiting samples are dropped, not moved");
        LateRuns().Should().ContainSingle("nothing reopens after a cancel");

        var later = Burst(T + Min, T + 2 * Min);
        Offer(router, later);
        await At(router, TimeSpan.FromSeconds(10));
        await At(router, TimeSpan.FromSeconds(70));

        var second = LateRuns().Single(r => r.BackfillId != first);
        Row(first).State.Should().Be(BackfillStates.Cancelled);
        second.State.Should().Be(BackfillStates.Loading);
        second.FromMs.Should().Be(T + Min + 1000);
        _publisher.Delivered.Should().NotBeEmpty().And.OnlyContain(t => t.BackfillId == second.BackfillId.ToString()
                                                                        && t.EventTsMs > T + Min);
    }

    [Fact]
    public async Task A_late_run_left_open_by_an_earlier_process_is_closed_at_start()
    {
        var manual = (await _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "AIC7" }, T, T + Bf.Hour,
            BackfillTriggers.Manual, "tester"), default)).BackfillId!.Value;
        var id = (await _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101" }, T, T + Min,
            BackfillTriggers.LateLive, LateSampleRouter.CreatedBy), default)).BackfillId!.Value;
        await _store.TryTransitionAsync(id, BackfillStates.Queued, BackfillStates.Loading, null, default);
        await _store.SaveProgressAsync(id, new BackfillProgress(new BackfillCursor(), 30, 10, 0),
            new BackfillRunHour(id, "FIC101", T, 0, 10), default);
        _ours.Add("FIC101", Enumerable.Range(0, 10).Select(k => T + 1000 + k * 5000L));

        await At(Router(), TimeSpan.Zero);

        Row(id).State.Should().Be(BackfillStates.Loaded);
        _publisher.Events.Should().ContainSingle().Which.Published.Should().Be(10);
        Row(manual).State.Should().Be(BackfillStates.Queued, "the runner's runs are not the router's");
    }
}

/// <summary>CHG-228 Task 1.7 - the real DI: the router is the hosted service and the live door's router, and it
/// publishes through its own publisher instance (the runner's run-start drain would clear its latched error).</summary>
[Collection("late-samples")]
public class LateSampleRouterWiringTests
{
    private sealed class NoKafka : IBackfillKafkaSink
    {
        public Task ProduceAsync(string topic, Confluent.Kafka.Message<string, string> message, CancellationToken ct) => Task.CompletedTask;
        public void Produce(string topic, Confluent.Kafka.Message<string, string> message, Action<Exception?> onDelivered) { }
        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Time moves only by the waits the pacer asks for.</summary>
    private sealed class PacingClock : IBackfillClock
    {
        public TimeSpan Elapsed { get; private set; }
        public Task DelayAsync(TimeSpan delay, CancellationToken ct) { Elapsed += delay; return Task.CompletedTask; }
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings, PacingClock? clock = null)
    {
        settings["Kafka:BootstrapServers"] = "";
        settings["IotDb:LoopRootPrefix"] = "root.hdpev2.cpm";
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton(NpgsqlDataSource.Create("Host=nowhere;Database=none"));
        services.AddSingleton<DataSourceRepository>();
        services.AddSingleton(new CredentialCipher(new string('k', 32)));
        services.AddSingleton<IAuditEmitter>(new FakeAudit());
        services.AddSingleton(sp => new CplmRegistryClient(new HttpClient(), config));
        services.AddSingleton<ILoopSampleSink, LoopSamplePipelineProducer>();
        services.AddBackfillPublisher();
        services.AddSingleton<IBackfillKafkaSink, NoKafka>();   // stands in for Kafka (nothing connects)
        if (clock is not null) services.AddSingleton<IBackfillClock>(clock);
        services.AddBackfillRuns();
        services.AddBackfillRollupAndRunEvents();
        services.AddLateSampleRouting();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    [Fact]
    public void Wiring_registers_the_router_with_its_own_publisher()
    {
        using var sp = Build(new() { ["LateRouting:QuietMinutes"] = "12" });

        var router = sp.GetServices<IHostedService>().OfType<LateSampleRouter>().Should().ContainSingle().Subject;
        sp.GetRequiredService<ILateSampleRouter>().Should().BeSameAs(router);
        sp.GetRequiredService<LateRoutingOptions>().Should().Be(new LateRoutingOptions(QuietMinutes: 12));
        sp.GetRequiredService<LateRoutingOptions>().MaxSamplesPerSecond.Should().Be(1000);
        sp.GetRequiredService<LateRoutingOptions>().MaxBufferedPerLoop.Should().Be(20_000, "controller ruling: about 290 MB for 161 loops");
        router.MaxAgeDays.Should().Be(90);
        var own = router.ResolvePublisher();
        own.Should().BeOfType<BackfillSampleProducer>().And.NotBeSameAs(sp.GetRequiredService<IBackfillPublisher>());
        router.ResolvePublisher().Should().BeSameAs(own, "one instance for the router's lifetime");
    }

    [Fact]
    public async Task The_router_paces_with_its_own_rate_setting()
    {
        // Controller ruling: LateRouting:MaxSamplesPerSecond bounds the router, Backfill:MaxSamplesPerSecond the runner.
        var clock = new PacingClock();
        using var sp = Build(new() { ["LateRouting:MaxSamplesPerSecond"] = "250", ["Backfill:MaxSamplesPerSecond"] = "5000" },
            clock);
        var tuple = new LoopTuple("FIC101", 1, 2, 40, 42, 30, null, "AUT", "GOOD", "FLOW", "marun", null, null, null,
            null, new Dictionary<string, double>());
        async Task<TimeSpan> ThousandSamples(IBackfillPublisher p)
        {
            var start = clock.Elapsed;
            for (var i = 0; i < 1000; i++) await p.PublishAsync(tuple, default);
            return clock.Elapsed - start;
        }

        (await ThousandSamples(sp.GetServices<IHostedService>().OfType<LateSampleRouter>().Single().ResolvePublisher()))
            .Should().BeCloseTo(TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(20), "1000 samples at 250 per second");
        (await ThousandSamples(sp.GetRequiredService<IBackfillPublisher>()))
            .Should().BeCloseTo(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20), "the runner keeps 5000 per second");
    }
}
