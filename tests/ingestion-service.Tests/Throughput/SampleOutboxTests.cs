using Confluent.Kafka;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Throughput;

/// <summary>CHG-454: samples leave in one batch per grid tick, and a Kafka stall loses none of them.</summary>
public sealed class SampleOutboxTests : IDisposable
{
    private readonly GateSink _sink = new();
    private readonly ListLogger _log = new();
    private readonly SubscriberStatus _status = new() { ConfigId = Guid.NewGuid(), Name = "outbox-test" };
    private readonly CancellationTokenSource _stop = new();

    public void Dispose() => _stop.Cancel();

    private readonly System.Collections.Concurrent.ConcurrentQueue<(long From, long To)> _holes = new();

    private SampleOutbox Outbox(int capacity = 1000)
    {
        var box = new SampleOutbox(_sink, _status, capacity, _log, retryDelay: TimeSpan.FromMilliseconds(20),
            onHole: (from, to) => _holes.Enqueue((from, to)));
        _ = box.RunAsync(_stop.Token);
        return box;
    }

    private static LoopTuple[] Tick(long ts, params string[] loops) => loops.Select(l => Rig.Sample(l, ts)).ToArray();
    private long[] DeliveredTs(string loop) => _sink.Delivered.Where(t => t.LoopId == loop).Select(t => t.EventTsMs).ToArray();

    [Fact]
    public async Task A_tick_is_sent_as_one_batch_not_one_sample_after_the_other()
    {
        _sink.FreezeSamples();
        var box = Outbox();
        box.Enqueue(Tick(1000, Enumerable.Range(0, 200).Select(i => $"L{i}").ToArray()));

        (await Rig.Until(() => _sink.InFlight == 200)).Should().BeTrue("all 200 samples wait for Kafka together");
        _sink.ReleaseSamples();
        (await Rig.Until(() => box.Count == 0)).Should().BeTrue();
        _status.TuplesEmitted.Should().Be(200);
    }

    [Fact]
    public async Task A_Kafka_stall_loses_nothing_and_keeps_each_loops_order()
    {
        _sink.FreezeSamples();
        var box = Outbox();
        for (var t = 1; t <= 50; t++) box.Enqueue(Tick(t * 5000, "A", "B"));   // returns at once, Kafka still frozen

        (await Rig.Until(() => _sink.InFlight == 2)).Should().BeTrue();
        await Task.Delay(50);
        _sink.SampleAttempts.Should().Be(2, "a later tick never overtakes one Kafka has not confirmed");
        box.Count.Should().Be(100);

        _sink.ReleaseSamples();
        (await Rig.Until(() => box.Count == 0)).Should().BeTrue();
        var expected = Enumerable.Range(1, 50).Select(t => t * 5000L);
        DeliveredTs("A").Should().Equal(expected);
        DeliveredTs("B").Should().Equal(expected);
        _status.SamplesDropped.Should().Be(0);
    }

    [Fact]
    public async Task Only_the_refused_samples_are_sent_again_and_before_the_next_tick()
    {
        var refusals = 3;
        _sink.Refuse = t => t.LoopId == "B" && t.EventTsMs == 5000 && Interlocked.Decrement(ref refusals) >= 0;
        var box = Outbox();
        box.Enqueue(Tick(5000, "A", "B"));
        box.Enqueue(Tick(10000, "A", "B"));

        (await Rig.Until(() => box.Count == 0)).Should().BeTrue();
        DeliveredTs("A").Should().Equal(5000, 10000);
        DeliveredTs("B").Should().Equal(5000, 10000);
        _status.KafkaFailures.Should().Be(3);
        _status.TuplesEmitted.Should().Be(4);
    }

    /// <summary>For example a MODE text of more than 1 MB: Kafka will never take that sample, however often it is sent.</summary>
    [Fact]
    public async Task A_sample_Kafka_can_never_take_is_given_up_and_the_other_loops_go_on()
    {
        _sink.Refuse = t => t.LoopId == "B";
        _sink.Refusal = () => new ProduceException<string, string>(new Error(ErrorCode.MsgSizeTooLarge), new DeliveryResult<string, string>());
        var box = Outbox();
        for (var t = 1; t <= 3; t++) box.Enqueue(Tick(t * 5000, "A", "B"));

        (await Rig.Until(() => box.Count == 0)).Should().BeTrue("one bad sample must not stop every loop");
        DeliveredTs("A").Should().Equal(5000, 10000, 15000);
        _status.SamplesDropped.Should().Be(3);
        _sink.SampleAttempts.Should().Be(6, "sending it again is of no use");
        _log.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Text.Contains("loop B"));
        _holes.Should().BeEmpty("one loop's sample is not a gap of the whole source");
    }

    [Fact]
    public async Task A_full_outbox_drops_the_oldest_waiting_ticks_counts_them_and_says_so()
    {
        _sink.FreezeSamples();
        var box = Outbox(capacity: 10);
        box.Enqueue(Tick(1000, "A", "B"));
        (await Rig.Until(() => _sink.InFlight == 2)).Should().BeTrue();
        for (var t = 2; t <= 8; t++) box.Enqueue(Tick(t * 1000, "A", "B"));   // 16 samples for a capacity of 10

        box.Count.Should().Be(10);
        _status.SamplesDropped.Should().Be(6);
        _log.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Text.Contains("dropped"));

        _sink.ReleaseSamples();
        (await Rig.Until(() => box.Count == 0)).Should().BeTrue();
        DeliveredTs("A").Should().Equal(1000, 5000, 6000, 7000, 8000);   // 2000 to 4000 gone; the one in flight kept
        _holes.Should().Equal((1999, 5000));   // from just before the first lost sample to the first one Kafka has again
    }

    [Fact]
    public async Task Until_the_hole_is_over_the_lost_samples_count_as_not_confirmed()
    {
        _sink.FreezeSamples();
        var box = Outbox(capacity: 4);
        box.Enqueue(Tick(1000, "A"));
        (await Rig.Until(() => _sink.InFlight == 1)).Should().BeTrue();
        for (var t = 2; t <= 8; t++) box.Enqueue(Tick(t * 1000, t == 2 ? "LostOnly" : "A", "B"));

        // A is still waiting from 1000 on. B and LostOnly lost their samples from 2000 on; LostOnly has none waiting.
        box.FirstUnsentEventTs().Should().BeEquivalentTo(
            new Dictionary<string, long> { ["A"] = 1000, ["B"] = 2000, ["LostOnly"] = 2000 });
        _holes.Should().BeEmpty("the hole has no end yet");

        _sink.ReleaseSamples();
        (await Rig.Until(() => box.Count == 0 && _holes.Count == 1)).Should().BeTrue();
        box.FirstUnsentEventTs().Should().BeEmpty();
    }

    [Fact]
    public async Task Two_stalls_give_two_holes()
    {
        var box = Outbox(capacity: 2);
        for (var stall = 0; stall < 2; stall++)
        {
            var t0 = 1000 + stall * 100_000;
            _sink.FreezeSamples();
            box.Enqueue(Tick(t0, "A"));
            (await Rig.Until(() => _sink.InFlight == 1)).Should().BeTrue();
            for (var t = 1; t <= 4; t++) box.Enqueue(Tick(t0 + t * 1000, "A"));
            _sink.ReleaseSamples();
            (await Rig.Until(() => box.Count == 0)).Should().BeTrue();
        }
        (await Rig.Until(() => _holes.Count == 2)).Should().BeTrue();
        _holes.Should().Equal((1999, 5000), (101_999, 105_000));
    }

    [Fact]
    public async Task It_tells_the_age_and_the_first_unsent_time_of_each_loop()
    {
        _sink.FreezeSamples();
        var box = Outbox();
        box.OldestUnsentIngestMs.Should().BeNull();
        box.Enqueue(new[] { Rig.Sample("A", 1000, ingestTs: 1200), Rig.Sample("B", 900, ingestTs: 1200) });
        box.Enqueue(new[] { Rig.Sample("B", 6000, ingestTs: 6200), Rig.Sample("C", 6100, ingestTs: 6200) });

        (await Rig.Until(() => _sink.InFlight == 2)).Should().BeTrue();
        box.OldestUnsentIngestMs.Should().Be(1200);
        box.FirstUnsentEventTs().Should().BeEquivalentTo(new Dictionary<string, long> { ["A"] = 1000, ["B"] = 900, ["C"] = 6100 });

        _sink.ReleaseSamples();
        (await box.DrainAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        box.OldestUnsentIngestMs.Should().BeNull();
        box.FirstUnsentEventTs().Should().BeEmpty();
    }

    [Fact]
    public async Task Draining_gives_up_at_its_time_limit()
    {
        _sink.FreezeSamples();
        var box = Outbox();
        box.Enqueue(Tick(1000, "A"));
        (await box.DrainAsync(TimeSpan.FromMilliseconds(100))).Should().BeFalse();
        box.Count.Should().Be(1);
    }

    [Fact]
    public void Without_Kafka_configured_nothing_piles_up()
    {
        var box = new SampleOutbox(new GateSink { Enabled = false }, _status, 10, _log);
        box.Enqueue(Tick(1000, "A"));
        box.Count.Should().Be(0);
    }
}
