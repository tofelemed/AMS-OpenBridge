using FluentAssertions;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Throughput;

/// <summary>CHG-454: dead letters are written behind the message path; when they cannot be, they are counted.</summary>
public class DeadLetterWriterTests
{
    private readonly GateSink _sink = new();
    private readonly SubscriberStatus _status = new() { ConfigId = Guid.NewGuid(), Name = "dlq-test" };

    private static DeadLetterRecord Letter(int i) => new(DlqReasons.MalformedJson, Guid.Empty, "t", "{}", i, null);
    private DeadLetterWriter Writer(int capacity = 100, ILoopSampleSink? sink = null) => new(sink ?? _sink, _status, capacity, new ListLogger());

    [Fact]
    public async Task Letters_reach_Kafka_in_the_order_written()
    {
        await using var writer = Writer();
        for (var i = 0; i < 50; i++) writer.Write($"k{i}", Letter(i));

        (await Rig.Until(() => _sink.DeadLetters.Count == 50)).Should().BeTrue();
        _sink.DeadLetters.Select(d => d.Record.ReceivedAtMs).Should().BeInAscendingOrder();
        _status.DeadLettersDropped.Should().Be(0);
    }

    [Fact]
    public async Task When_Kafka_stops_writing_never_blocks_and_the_overflow_is_counted()
    {
        _sink.FreezeDeadLetters();
        await using var writer = Writer(capacity: 100);

        for (var i = 0; i < 1000; i++) writer.Write("k", Letter(i));   // returns although Kafka confirms nothing

        var dropped = _status.DeadLettersDropped;
        dropped.Should().BeGreaterThanOrEqualTo(400, "one batch of 500 on its way and 100 waiting are the most it holds");
        _sink.ReleaseDeadLetters();
        (await Rig.Until(() => _sink.DeadLetters.Count == 1000 - dropped)).Should().BeTrue("every other letter is written");
    }

    private sealed class FailingSink : ILoopSampleSink
    {
        public int Tried;
        public bool Enabled => true;
        public Task PublishTupleAsync(LoopTuple tuple, CancellationToken ct) => Task.CompletedTask;
        public Task PublishDeadLetterAsync(string key, DeadLetterRecord record, CancellationToken ct) =>
            Interlocked.Increment(ref Tried) == 1 ? throw new InvalidOperationException("no broker") : Task.CompletedTask;
    }

    [Fact]
    public async Task A_failed_letter_is_counted_and_the_next_one_still_goes_out()
    {
        var sink = new FailingSink();
        await using var writer = Writer(sink: sink);
        writer.Write("a", Letter(1));
        (await Rig.Until(() => _status.DeadLettersDropped == 1)).Should().BeTrue();
        writer.Write("b", Letter(2));

        (await Rig.Until(() => sink.Tried == 2)).Should().BeTrue();
        _status.DeadLettersDropped.Should().Be(1);
        _status.KafkaFailures.Should().Be(1);
    }

    [Fact]
    public async Task Stopping_writes_what_is_waiting()
    {
        var writer = Writer();
        for (var i = 0; i < 20; i++) writer.Write("k", Letter(i));
        await writer.DisposeAsync();
        _sink.DeadLetters.Should().HaveCount(20);
    }
}
