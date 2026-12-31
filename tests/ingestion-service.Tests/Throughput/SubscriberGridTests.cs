using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Traverse.Tests.IngestionService.Gaps;
using Xunit;

namespace Traverse.Tests.IngestionService.Throughput;

/// <summary>CHG-454: the running subscriber (its real timers, no broker) while Kafka or the database does not answer.</summary>
public class SubscriberGridTests
{
    private sealed class FakeState : ILoopStateStore
    {
        public readonly ConcurrentQueue<IReadOnlyList<LoopStateRow>> Saves = new();
        public Func<CancellationToken, Task> OnSave = _ => Task.CompletedTask;
        public Task<IReadOnlyList<LoopStateRow>> LoadAsync(Guid configId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LoopStateRow>>(Array.Empty<LoopStateRow>());
        public async Task SaveAsync(Guid configId, IEnumerable<LoopStateRow> rows, CancellationToken ct)
        {
            Saves.Enqueue(rows.ToList());
            await OnSave(ct);
        }
    }

    private readonly GateSink _sink = new();
    private readonly FakeState _state = new();
    private readonly ListLogger _log = new();
    private readonly SubscriberStatus _status = new() { ConfigId = Guid.NewGuid(), Name = "grid-test" };

    private OtLoopSubscriber Subscriber(IngestionOptions? options = null, GapDetectorFactory? gaps = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Services:CplmApi"] = "http://127.0.0.1:1" }).Build();
        var row = new DataSourceRow
        {
            ConfigId = _status.ConfigId, Name = _status.Name, ProfileType = "MQTT_LOOP_SAMPLES", TimeoutSeconds = 1,
            ConnectionUrl = "mqtt://127.0.0.1:1", Username = "x", ProfileConfig = "{}",
        };
        var db = Rig.DeadDb();
        return new OtLoopSubscriber(row, "", new LoopIngestConfig { GridSeconds = 1, ModeValueMap = new() { ["4"] = "AUT" } }.Resolve(),
            new[] { "OT/#" }, 1, new CplmRegistryClient(new HttpClient(), config), _sink, new UnknownSourceInventory(),
            new UnknownSourceRepository(db), new DataSourceRepository(db), _status, _log,
            new LoopRegistryCache(new[] { Rig.Loop }), stateRepo: _state, gaps: gaps, options: options);
    }

    /// <summary>PV, SP and OP every 200 ms for this long; returns the source time of the last one.</summary>
    private static async Task<long> Feed(OtLoopSubscriber sub, int ms)
    {
        long ts = 0;
        for (var until = Environment.TickCount64 + ms; Environment.TickCount64 < until; await Task.Delay(200))
        {
            ts = Rig.Now;
            foreach (var p in new[] { "PV", "SP", "OP" }) await sub.ProcessAsync(Rig.Topic("FIC10302", p), Rig.Body(1, ts), false, default);
        }
        return ts;
    }

    private long[] Seconds() => _sink.Delivered.Select(t => t.IngestTsMs / 1000).ToArray();

    [Fact]
    public async Task Every_grid_slot_of_a_Kafka_stall_is_delivered_afterwards()
    {
        await using var sub = Subscriber();
        await sub.StartAsync(default);
        await Feed(sub, 1500);
        _sink.FreezeSamples();
        await Feed(sub, 4000);
        _sink.ReleaseSamples();
        await Feed(sub, 1500);
        (await Rig.Until(() => sub.Outbox.Count == 0)).Should().BeTrue();

        var slots = Seconds();
        slots.Length.Should().BeGreaterThanOrEqualTo(6);
        slots.Should().Equal(Enumerable.Range(0, slots.Length).Select(i => slots[0] + i), "one sample for each one-second slot, in order");
    }

    [Fact]
    public async Task A_database_that_hangs_does_not_stop_the_grid()
    {
        _state.OnSave = ct => Task.Delay(Timeout.Infinite, ct);
        await using var sub = Subscriber();
        await sub.StartAsync(default);
        await Feed(sub, 4000);

        _state.Saves.Should().NotBeEmpty("the save was started and never came back");
        _sink.Delivered.Count.Should().BeGreaterThanOrEqualTo(3);
        _state.OnSave = _ => Task.CompletedTask;   // the last save at the stop has no cancellation
    }

    [Fact]
    public async Task The_stored_state_never_calls_a_sample_emitted_that_Kafka_does_not_have()
    {
        var sub = Subscriber();
        await sub.StartAsync(default);
        await Feed(sub, 1500);
        (await Rig.Until(() => sub.Outbox.Count == 0)).Should().BeTrue();
        _sink.FreezeSamples();
        await Feed(sub, 2500);
        var firstUnsent = sub.Outbox.FirstUnsentEventTs()["FIC10302"];
        var confirmed = _sink.Delivered.Max(t => t.EventTsMs);

        await sub.DisposeAsync();   // Kafka still frozen: the last save happens with samples waiting

        var saved = _state.Saves.Last().Single().LastEmittedTsMs;
        saved.Should().BeLessThan(firstUnsent).And.BeGreaterThanOrEqualTo(confirmed);
    }

    [Fact]
    public async Task Samples_dropped_in_a_long_stall_are_recorded_for_the_backfill()
    {
        var register = new FakeGapStore();
        var sub = Subscriber(new IngestionOptions(OutboxCapacity: 2),
            new GapDetectorFactory(register, new GapOptions(), NullLoggerFactory.Instance));
        await sub.StartAsync(default);
        _sink.FreezeSamples();
        var t0 = Rig.Now - 3_600_000;
        for (var i = 0; i < 5; i++)   // ten minutes apart: the ticks at 10, 20 and 30 minutes are dropped
        {
            sub.Outbox.Enqueue(new[] { Rig.Sample("FIC10302", t0 + i * 600_000L) });
            (await Rig.Until(() => _sink.InFlight == 1)).Should().BeTrue();
        }
        _status.SamplesDropped.Should().Be(3);
        _sink.ReleaseSamples();
        (await Rig.Until(() => sub.Outbox.Count == 0)).Should().BeTrue();
        await sub.DisposeAsync();

        register.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            LoopId = (string?)null, StartMs = t0 + 600_000 - 1, EndMs = (long?)(t0 + 2_400_000), State = GapStates.Closed,
        });
    }

    [Fact]
    public async Task A_stopped_feed_is_shown_and_logged_once_as_an_error()
    {
        await using var sub = Subscriber(new IngestionOptions(StallSeconds: 1));
        await sub.StartAsync(default);

        (await Rig.Until(() => _status.Feed is { Degraded: true })).Should().BeTrue();
        await Task.Delay(1500);
        var line = _log.Lines.Where(l => l.Text.Contains("FEED DEGRADED")).Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Error);
        line.Text.Should().Contain("no message");
        _log.Lines.Should().NotContain(l => l.Text.Contains("RECOVERED"));
    }

    [Fact]
    public async Task Replays_of_old_values_by_the_broker_do_not_hide_a_stopped_feed()
    {
        await using var sub = Subscriber(new IngestionOptions(StallSeconds: 2));
        await sub.StartAsync(default);
        for (var i = 0; i < 40 && _status.Feed is not { Degraded: true }; i++, await Task.Delay(100))
            await sub.ProcessAsync(Rig.Topic("FIC10302", "PV"), Rig.Body(1, Rig.Now - 86_400_000), retained: true, default);

        _status.Feed!.Degraded.Should().BeTrue("the broker reconnects and replays, the plant sends nothing");
    }

    [Fact]
    public async Task With_the_deadletter_policy_an_unregistered_loop_also_gets_a_dead_letter()
    {
        await using var sub = Subscriber(new IngestionOptions(UnregisteredPolicy.DeadLetter));
        await sub.ProcessAsync(Rig.Topic("FIC99999", "PV"), Rig.Body(10, Rig.Now), false, default);

        _status.Parked.Should().Be(1);
        (await Rig.Until(() => _sink.DeadLetters.Count == 1)).Should().BeTrue();
        _sink.DeadLetters.Single().Record.Reason.Should().Be(DlqReasons.LoopNotRegistered);
    }

    [Fact]
    public async Task Lag_is_taken_from_changed_live_values_only()
    {
        await using var sub = Subscriber();
        var t = Rig.Now;
        async Task<long?> Send(string p, long ts, bool retained = false)
        {
            await sub.ProcessAsync(Rig.Topic("FIC10302", p), Rig.Body(1, ts), retained, default);
            sub.Feed.SecondsWithoutMessage("FIC10302", Rig.Now).Should().BeLessThan(2, "every message of the loop counts here");
            return sub.Feed.LagOf("FIC10302");
        }

        (await Send("SP", t - 3_600_000, retained: true)).Should().BeNull("a retained replay is old by nature");
        (await Send("SP", t - 3_600_000)).Should().BeNull("the same value again");
        (await Send("PV", t - 90_000)).Should().BeNull("the first value of a signal may be old");
        (await Send("PV", t - 80_000)).Should().BeInRange(80_000, 85_000);
    }
}
