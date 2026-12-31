using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService;

/// <summary>
/// CHG-228 Task 1.7 (owner decision 11): the live door. A message older than its loop's newest member by more than
/// past_skew_max_seconds never reaches the live joiner: it goes to the late-sample router, or to the DLQ (TOO_OLD) when
/// it is older than Backfill:MaxAgeDays. Driven through the subscriber's own message path (no broker, no database).
/// </summary>
[Collection("late-samples")]
public class LateSampleGuardTests
{
    private static readonly RegistryLoop Loop = new("FIC10302", "aaaa", "hdpe", "section_100", "u1001", "FIC", true);
    private const long Day = 86_400_000;

    internal sealed class FakeLateRouter : ILateSampleRouter
    {
        public readonly List<(RegistryLoop Loop, string Fcs, OtParameterPoint Point, LateSource Source)> Offers = new();
        public int MaxAgeDays => 90;
        public void Offer(RegistryLoop loop, string sourceFcs, OtParameterPoint point, LateSource source) =>
            Offers.Add((loop, sourceFcs, point, source));
    }

    private sealed class RecordingSink : ILoopSampleSink
    {
        public readonly ConcurrentQueue<(string Key, DeadLetterRecord Record)> DeadLetters = new();
        public bool Enabled => true;
        public Task PublishTupleAsync(LoopTuple tuple, CancellationToken ct) => Task.CompletedTask;
        public Task PublishDeadLetterAsync(string key, DeadLetterRecord record, CancellationToken ct)
        {
            DeadLetters.Enqueue((key, record));
            return Task.CompletedTask;
        }
    }

    private sealed record Door(OtLoopSubscriber Subscriber, RecordingSink Sink, FakeLateRouter Router, Guid SourceId);

    private static Door Subscriber(int? pastSkew = null, bool withRouter = true, ILateSampleRouter? realRouter = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Services:CplmApi"] = "http://127.0.0.1:1",
        }).Build();
        // Created lazily: never opened by the message path.
        var dead = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Username=x;Password=x;Database=x;Timeout=1");
        var row = new DataSourceRow
        {
            ConfigId = Guid.NewGuid(), Name = "late-door-test", ProfileType = "MQTT_LOOP_SAMPLES",
            ConnectionUrl = "mqtt://127.0.0.1:1", Username = "x", ProfileConfig = "{}",
        };
        var settings = new LoopIngestConfig { PastSkewMaxSeconds = pastSkew, ModeValueMap = new() { ["4"] = "AUT" } }.Resolve();
        var sink = new RecordingSink();
        var router = new FakeLateRouter();
        var subscriber = new OtLoopSubscriber(row, "", settings, new[] { "OT/#" }, 1,
            new CplmRegistryClient(new HttpClient(), config), sink, new UnknownSourceInventory(),
            new UnknownSourceRepository(dead), new DataSourceRepository(dead),
            new SubscriberStatus { ConfigId = row.ConfigId, Name = row.Name }, NullLogger.Instance,
            new LoopRegistryCache(new[] { Loop }), lateRouter: realRouter ?? (withRouter ? router : null));
        return new Door(subscriber, sink, router, row.ConfigId);
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static Task Send(OtLoopSubscriber s, string param, double value, long ts, bool retained = false) =>
        s.ProcessAsync($"OT/HDPE/FCS0101/Flow/FIC10302/PIDParams/{param}", Encoding.UTF8.GetBytes(
            $"{{\"value\":{value.ToString(CultureInfo.InvariantCulture)},\"quality\":\"GOOD\",\"ts\":{ts}}}"), retained, default);

    /// <summary>PV, SP, OP, MODE, VP and P at <paramref name="ts"/>: every signal's newest value is then ts.</summary>
    private static async Task Live(OtLoopSubscriber s, long ts)
    {
        await Send(s, "PV", 40, ts);
        await Send(s, "SP", 42, ts);
        await Send(s, "OP", 30, ts);
        await Send(s, "MODE", 4, ts);
        await Send(s, "VP", 31, ts);
        await Send(s, "P", 2, ts);
    }

    private static (double Value, long TsMs) Member(OtLoopSubscriber s, string role)
    {
        var m = s.Joiner.StateSnapshot().Single().Members[role];
        return (m.Value, m.TsMs);
    }

    private static (double Value, long TsMs) Pv(OtLoopSubscriber s) => Member(s, "pv");

    [Fact]
    public async Task Sample_older_than_newest_by_more_than_limit_goes_to_router()
    {
        var door = Subscriber();
        var newest = NowMs() - 1000;
        await Live(door.Subscriber, newest);

        await Send(door.Subscriber, "PV", 12.5, newest - 301_000);

        var offer = door.Router.Offers.Should().ContainSingle().Subject;
        offer.Loop.LoopId.Should().Be("FIC10302");
        offer.Fcs.Should().Be("FCS0101");
        offer.Point.Should().BeEquivalentTo(new { Parameter = "PV", TsMs = newest - 301_000, NumericValue = 12.5, Quality = "GOOD" });
        offer.Source.DataSourceId.Should().Be(door.SourceId);
        offer.Source.Settings.PastSkewMaxSeconds.Should().Be(300);
        Pv(door.Subscriber).Should().Be((40, newest), "the live joiner keeps its newer value");
        await door.Subscriber.DisposeAsync();   // CHG-454: dead letters are written behind the message path
        door.Sink.DeadLetters.Should().BeEmpty();
    }

    [Fact]
    public async Task Sample_within_limit_is_accepted_live()
    {
        var door = Subscriber();
        var newest = NowMs() - 1000;
        await Live(door.Subscriber, newest);

        await Send(door.Subscriber, "PV", 12.5, newest - 300_000);   // exactly the limit: not "more than"

        door.Router.Offers.Should().BeEmpty();
        // Task 1.2e (P2): live, but older than the PV the joiner holds, so the joiner ignores it and counts it.
        Pv(door.Subscriber).Should().Be((40, newest));
        door.Subscriber.Joiner.OlderIgnored.Should().Be(1);
    }

    [Fact]
    public async Task First_sample_of_a_loop_is_accepted()
    {
        var door = Subscriber();

        await Send(door.Subscriber, "PV", 7, NowMs() - 30 * Day);

        door.Router.Offers.Should().BeEmpty();
        Pv(door.Subscriber).Value.Should().Be(7);
    }

    [Fact]
    public async Task Limit_zero_disables_guard()
    {
        var door = Subscriber(pastSkew: 0);
        var newest = NowMs() - 1000;
        await Live(door.Subscriber, newest);

        await Send(door.Subscriber, "PV", 12.5, newest - 3_600_000);

        door.Router.Offers.Should().BeEmpty();
        Pv(door.Subscriber).Should().Be((40, newest), "Task 1.2e (P2): the joiner never takes an older value");
        door.Subscriber.Joiner.OlderIgnored.Should().Be(1);
    }

    [Fact]
    public async Task Older_than_90_days_goes_to_DLQ_TOO_OLD()
    {
        var door = Subscriber();
        var newest = NowMs() - 1000;
        await Live(door.Subscriber, newest);
        var tooOld = IngestionMetrics.LateSampleCount(LateOutcomes.TooOld);

        await Send(door.Subscriber, "PV", 12.5, newest - 91 * Day);

        await door.Subscriber.DisposeAsync();   // CHG-454: dead letters are written behind the message path
        var dlq = door.Sink.DeadLetters.Should().ContainSingle().Subject;
        dlq.Record.Reason.Should().Be(DlqReasons.TooOld).And.Be("TOO_OLD");
        dlq.Key.Should().Be("FIC10302");
        dlq.Record.ConfigId.Should().Be(door.SourceId);
        door.Router.Offers.Should().BeEmpty();
        Pv(door.Subscriber).Should().Be((40, newest));
        IngestionMetrics.LateSampleCount(LateOutcomes.TooOld).Should().Be(tooOld + 1);
    }

    [Fact]
    public async Task Late_messages_never_change_the_live_joiner_state()
    {
        var newest = NowMs() - 1000;
        var control = Subscriber();
        var door = Subscriber();
        await Live(control.Subscriber, newest);
        await Live(door.Subscriber, newest);
        control.Subscriber.Joiner.ConsumeNewMemberFlag();
        door.Subscriber.Joiner.ConsumeNewMemberFlag();
        var before = JsonSerializer.Serialize(door.Subscriber.Joiner.StateSnapshot());

        // A replayed burst of every signal the loop holds (members, MODE and an extra), and one beyond 90 days.
        foreach (var (param, value) in new[] { ("PV", 1.0), ("SP", 2.0), ("OP", 3.0), ("MODE", 2.0), ("VP", 4.0), ("P", 5.0) })
            for (var k = 1; k <= 3; k++)
                await Send(door.Subscriber, param, value + k, newest - 600_000 * k);
        await Send(door.Subscriber, "PV", 99, newest - 100 * Day);

        JsonSerializer.Serialize(door.Subscriber.Joiner.StateSnapshot()).Should().Be(before);
        door.Subscriber.Joiner.ConsumeNewMemberFlag().Should().BeFalse("no late message added a role");
        door.Subscriber.Joiner.NewestMemberTsMs("FIC10302", "pv").Should().Be(newest);
        var tick = newest + 10_000;
        door.Subscriber.Joiner.Tick(tick, new LoopIngestConfig().Resolve()).Select(t => t.ToJson())
            .Should().Equal(control.Subscriber.Joiner.Tick(tick, new LoopIngestConfig().Resolve()).Select(t => t.ToJson()));
        door.Router.Offers.Should().HaveCount(18);
    }

    [Fact]
    public async Task Routed_late_samples_are_counted()
    {
        var door = Subscriber();
        var newest = NowMs() - 1000;
        await Live(door.Subscriber, newest);
        var routed = IngestionMetrics.LateSampleCount(LateOutcomes.Routed);

        await Send(door.Subscriber, "PV", 1, newest - 400_000);

        // The fake router does not count; the real one counts what it buffers (LateSampleRouterTests).
        IngestionMetrics.LateSampleCount(LateOutcomes.Routed).Should().Be(routed);
        door.Router.Offers.Should().ContainSingle();
    }

    [Fact]
    public async Task Without_a_router_the_door_behaves_as_before()
    {
        var door = Subscriber(withRouter: false);
        var newest = NowMs() - 1000;
        await Live(door.Subscriber, newest);

        await Send(door.Subscriber, "PV", 12.5, newest - 3_600_000);

        // The door lets it through as before; the joiner ignores it as older than its PV (Task 1.2e, P2).
        Pv(door.Subscriber).Should().Be((40, newest));
        door.Subscriber.Joiner.OlderIgnored.Should().Be(1);
    }

    [Fact]
    public async Task Retained_message_with_an_old_timestamp_goes_live_and_opens_no_late_run()
    {
        // Controller ruling: a broker replay of a topic's retained last value is not a store-and-forward flush.
        var store = new Backfill.FakeRunStore();
        var ours = new Backfill.FakeHistorian();
        var clock = new Backfill.FakeRunClock();
        var router = new LateSampleRouter(store, ours, new BackfillVerifier(store, ours, new Backfill.FakeRollup(), clock,
                new BackfillOptions(), NullLogger.Instance), () => new Backfill.FakePublisher(), new RecordingSink(), clock,
            new LateRoutingOptions(), new BackfillOptions(), NullLogger<LateSampleRouter>.Instance);
        var door = Subscriber(realRouter: router);
        var newest = NowMs() - 1000;
        await Live(door.Subscriber, newest);

        await Send(door.Subscriber, "SP", 41, newest - 3 * 3_600_000, retained: true);
        await router.PumpAsync(default);

        // Retained values go live exactly as before; the joiner keeps its newer SP (Task 1.2e, P2).
        Member(door.Subscriber, "sp").Should().Be((42, newest));
        door.Subscriber.Joiner.OlderIgnored.Should().Be(1);
        router.Pending("FIC10302").Should().Be(0);
        store.Rows.Should().BeEmpty("no late-run is opened");
    }

    [Fact]
    public async Task Old_SP_after_hours_without_SP_changes_is_not_late_when_its_own_last_value_is_older()
    {
        var door = Subscriber();
        var newest = NowMs() - 1000;
        await Send(door.Subscriber, "SP", 42, newest - 3 * 3_600_000);   // SP last changed 3 h ago
        await Send(door.Subscriber, "PV", 40, newest);
        await Send(door.Subscriber, "OP", 30, newest);

        await Send(door.Subscriber, "SP", 45, newest - 3_600_000);         // 1 h behind PV, 2 h ahead of SP

        door.Router.Offers.Should().BeEmpty("late is judged against the same signal");
        Member(door.Subscriber, "sp").Should().Be((45, newest - 3_600_000));
    }

    [Fact]
    public async Task Store_and_forward_burst_of_old_PV_values_is_routed()
    {
        var door = Subscriber();
        var newest = NowMs() - 1000;
        await Live(door.Subscriber, newest);

        for (var k = 0; k < 10; k++)
            await Send(door.Subscriber, "PV", 10 + k, newest - 30 * 60_000 + k * 5000);

        door.Router.Offers.Select(o => (o.Point.Parameter, o.Point.NumericValue))
            .Should().Equal(Enumerable.Range(0, 10).Select(k => ("PV", (double?)(10 + k))));
        Member(door.Subscriber, "pv").Should().Be((40, newest));
        Member(door.Subscriber, "sp").Should().Be((42, newest));
    }

    [Theory]
    [InlineData(null, 1_000, 300, false)]          // first sample of a loop
    [InlineData(1_000_000L, 700_000, 300, false)]  // exactly 300 s older
    [InlineData(1_000_000L, 699_999, 300, true)]   // more than 300 s older
    [InlineData(1_000_000L, 1, 0, false)]          // 0 = off
    [InlineData(1_000_000L, 2_000_000, 300, false)]// newer than the newest member
    public void Late_rule(long? newest, long sample, int skew, bool late) =>
        LateSampleGuard.IsLate(newest, sample, skew).Should().Be(late);

    [Fact]
    public void Past_skew_max_seconds_defaults_to_300_and_0_turns_it_off()
    {
        static int Resolved(string json) =>
            JsonSerializer.Deserialize<LoopIngestConfig>(json)!.Resolve().PastSkewMaxSeconds;

        Resolved("{}").Should().Be(300);
        Resolved("{\"past_skew_max_seconds\":0}").Should().Be(0);
        Resolved("{\"past_skew_max_seconds\":900}").Should().Be(900);
        DataSourceValidation.ValidateLoopIngest(new ProfileConfig { LoopIngest = new LoopIngestConfig { PastSkewMaxSeconds = -1 } })
            .Should().Be(("past_skew_max_seconds must be 0 (off) or more", "loop_ingest.past_skew_max_seconds"));
        DataSourceValidation.ValidateLoopIngest(new ProfileConfig { LoopIngest = new LoopIngestConfig { PastSkewMaxSeconds = 0 } })
            .Should().BeNull();
    }
}
