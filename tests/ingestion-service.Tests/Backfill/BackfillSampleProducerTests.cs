using System.Text.Json;
using Confluent.Kafka;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.4 - backfill samples go to their own topic, stamped with publish time, rate limited.</summary>
public class BackfillSampleProducerTests
{
    private const string Live = "traverse.cpa.loop.samples.v1";
    private const string Bf = "traverse.cpa.loop.samples.backfill.v1";
    private const string Runs = "traverse.cpa.backfill.runs.v1";
    private const long EventTs = 1_756_600_000_000;

    private sealed class FakeSink : IBackfillKafkaSink
    {
        public List<(string Topic, Message<string, string> Msg)> Sent { get; } = new();
        public Exception? DeliveryError { get; set; }
        public Task ProduceAsync(string topic, Message<string, string> message, CancellationToken ct)
        { Sent.Add((topic, message)); return Task.CompletedTask; }
        public void Produce(string topic, Message<string, string> message, Action<Exception?> onDelivered)
        { Sent.Add((topic, message)); onDelivered(DeliveryError); }
        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeClock : IBackfillClock
    {
        public TimeSpan Elapsed { get; private set; }
        public Task DelayAsync(TimeSpan d, CancellationToken ct) { Elapsed += d; return Task.CompletedTask; }
        public void Advance(TimeSpan d) => Elapsed += d;
    }

    private static IConfiguration Cfg(string? backfillTopic = Bf, int? rate = null, string runs = Runs)
    {
        var d = new Dictionary<string, string?>
        {
            ["Kafka:LoopSamplesTopic"] = Live,
            ["Kafka:BackfillSamplesTopic"] = backfillTopic,
            ["Kafka:BackfillRunsTopic"] = runs,
        };
        if (rate is { } r) d["Backfill:MaxSamplesPerSecond"] = r.ToString();
        return new ConfigurationBuilder().AddInMemoryCollection(d).Build();
    }

    private static LoopTuple Tuple(string loop = "FIC10302") =>
        new(loop, EventTs, EventTs + 1, 40, 42, 30, null, "AUTO", "GOOD", "FIC",
            "hdpe", null, null, null, null, new Dictionary<string, double>())
        { Historical = true, BackfillId = "11111111-2222-3333-4444-555555555555" };

    [Fact]
    public void Constructor_refuses_live_topic()
    {
        var act = () => new BackfillSampleProducer(Cfg(Live), new FakeSink(), new FakeClock());
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Publishes_to_backfill_topic_with_loop_key()
    {
        var sink = new FakeSink();
        var p = new BackfillSampleProducer(Cfg(), sink, new FakeClock());
        await p.PublishAsync(Tuple(), CancellationToken.None);
        var id = Guid.NewGuid();
        await p.PublishRunEventAsync(new BackfillRunEvent(id, "LOADED", new[] { "A", "B" }, 1, 2, "FILL_GAPS", 7,
            "ingestion", DateTimeOffset.Parse("2026-11-28T10:00:00Z")), CancellationToken.None);

        sink.Sent[0].Topic.Should().Be(Bf);
        sink.Sent[0].Msg.Key.Should().Be("FIC10302");
        sink.Sent[0].Msg.Value.Should().Contain("\"backfill_id\"").And.Contain("\"historical\":true");
        sink.Sent[1].Topic.Should().Be(Runs);
        sink.Sent[1].Msg.Key.Should().Be(id.ToString());
        using var doc = JsonDocument.Parse(sink.Sent[1].Msg.Value);
        var r = doc.RootElement;
        r.GetProperty("backfill_id").GetString().Should().Be(id.ToString());
        r.GetProperty("state").GetString().Should().Be("LOADED");
        r.GetProperty("loop_ids").GetArrayLength().Should().Be(2);
        r.GetProperty("from_ms").GetInt64().Should().Be(1);
        r.GetProperty("to_ms").GetInt64().Should().Be(2);
        r.GetProperty("mode").GetString().Should().Be("FILL_GAPS");
        r.GetProperty("published").GetInt64().Should().Be(7);
        r.GetProperty("origin").GetString().Should().Be("ingestion");
        r.GetProperty("at").GetString().Should().StartWith("2026-11-28T10:00:00");
        r.GetProperty("results_updated").ValueKind.Should().Be(JsonValueKind.Null);
        r.GetProperty("days_updated").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Rate_limit_spaces_publishing()
    {
        var clock = new FakeClock();
        var p = new BackfillSampleProducer(Cfg(rate: 5000), new FakeSink(), clock);
        for (var i = 0; i < 10_000; i++) await p.PublishAsync(Tuple(), CancellationToken.None);
        clock.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Record_timestamp_is_publish_time_not_event_time()
    {
        var sink = new FakeSink();
        var p = new BackfillSampleProducer(Cfg(), sink, new FakeClock());
        await p.PublishAsync(Tuple(), CancellationToken.None);
        var ts = sink.Sent[0].Msg.Timestamp;
        ts.Should().Be(Timestamp.Default);              // left unset: the producer stamps publish time
        ts.UnixTimestampMs.Should().NotBe(EventTs);
    }

    [Fact]
    public async Task Rate_limit_still_applies_after_an_idle_hour()
    {
        var clock = new FakeClock();
        var p = new BackfillSampleProducer(Cfg(rate: 5000), new FakeSink(), clock);
        for (var i = 0; i < 100; i++) await p.PublishAsync(Tuple(), CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(1));
        var before = clock.Elapsed;
        for (var i = 0; i < 10_000; i++) await p.PublishAsync(Tuple(), CancellationToken.None);
        (clock.Elapsed - before).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1.9));
    }

    [Theory]
    [InlineData(Live)]
    [InlineData(Bf)]
    public void Constructor_refuses_runs_topic_equal_to_live_or_samples_topic(string runs)
    {
        var act = () => new BackfillSampleProducer(Cfg(runs: runs), new FakeSink(), new FakeClock());
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Delivery_error_surfaces_on_next_flush()
    {
        var sink = new FakeSink { DeliveryError = new KafkaException(new Error(ErrorCode.Local_MsgTimedOut)) };
        var p = new BackfillSampleProducer(Cfg(), sink, new FakeClock());
        await p.PublishAsync(Tuple(), CancellationToken.None);
        var act = () => p.FlushAsync(CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Flush_succeeds_when_all_delivered()
    {
        var p = new BackfillSampleProducer(Cfg(), new FakeSink(), new FakeClock());
        await p.PublishAsync(Tuple(), CancellationToken.None);
        await p.FlushAsync(CancellationToken.None);
    }

    [Fact]
    public void Blank_bootstrap_fails_at_construction()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var act = () => new KafkaBackfillSink(cfg,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<KafkaBackfillSink>.Instance);
        act.Should().Throw<InvalidOperationException>();
    }
}
