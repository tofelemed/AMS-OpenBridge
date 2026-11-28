// CHG-238: the shared retry every cplm-api Postgres consumer runs its records through. Before it, a consume loop that hit a
// database error left the offset unstored but read on, so the next stored offset passed the failed record (lost). The fake
// topic below delivers records in offset order and honours Seek, as a Kafka partition does. No Kafka, no database.
using System.Net.Sockets;
using Confluent.Kafka;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Tests.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class ConsumerDbRetryTests
{
    private const string Topic = "traverse.cpa.clpm.gate.results.v1";
    private readonly List<TimeSpan> _waits = new();

    private ConsumerDbRetry Retry(FakeTopic topic, ConsumerRetryStats? stats = null, ConsumerHeartbeat? heartbeat = null,
        ILogger? log = null, Func<DateTimeOffset>? clock = null, Action<ConsumeResult<string, string>>? settled = null) =>
        new("results", topic, log ?? new ListLog(), heartbeat, stats, settled,
            wait: (d, _) => { _waits.Add(d); return Task.CompletedTask; }, clock: clock);

    /// <summary>Polls like a consume loop: next record, through the retry, until the topic is drained.</summary>
    private static async Task DrainAsync(FakeTopic topic, ConsumerDbRetry retry, Func<ConsumeResult<string, string>, Task<bool>> persist)
    {
        for (var polls = 0; polls < 200; polls++)
        {
            var record = topic.Next();
            if (record is null) return;
            await retry.ProcessAsync(record, _ => persist(record), CancellationToken.None);
        }
        throw new InvalidOperationException("the topic never drained");
    }

    internal static NpgsqlException Outage() =>
        new("Failed to connect to db:5432 (Password=hunter2)", new SocketException((int)SocketError.ConnectionRefused));

    [Fact]
    public async Task transient_db_error_seeks_back_and_retries_until_stored()
    {
        var topic = new FakeTopic(Topic, "A", "B", "C");
        var rows = new Dictionary<string, int>();
        var storedWhileDown = new List<List<long>>();
        var failuresLeft = 3;   // the database is away while B is first read, back after three tries
        var retry = Retry(topic);

        await DrainAsync(topic, retry, r =>
        {
            if (r.Message.Value == "B" && failuresLeft-- > 0)
            {
                storedWhileDown.Add(topic.Stored.ToList());
                throw Outage();
            }
            rows[r.Message.Value] = rows.GetValueOrDefault(r.Message.Value) + 1;
            return Task.FromResult(true);
        });

        storedWhileDown.Should().HaveCount(3).And.AllSatisfy(s => s.Should().Equal(0L), "no offset is stored while the error lasts");
        topic.Seeks.Should().Equal(new long[] { 1, 1, 1 }, "each failure seeks the partition back to B");
        rows.Should().Equal(new Dictionary<string, int> { ["A"] = 1, ["B"] = 1, ["C"] = 1 }, "every row once, none lost");
        topic.Stored.Should().Equal(0L, 1L, 2L);
        retry.State.Waiting.Should().BeFalse();
    }

    [Fact]
    public async Task backoff_doubles_and_caps_at_30s()
    {
        Enumerable.Range(1, 8).Select(ConsumerDbRetry.Backoff).Select(t => t.TotalSeconds)
            .Should().Equal(1, 2, 4, 8, 16, 30, 30, 30);

        var topic = new FakeTopic(Topic, "A", "B");
        var failuresLeft = 8;
        var bFails = 1;
        await DrainAsync(topic, Retry(topic), r =>
        {
            if (r.Message.Value == "A" && failuresLeft-- > 0) throw Outage();
            if (r.Message.Value == "B" && bFails-- > 0) throw Outage();
            return Task.FromResult(true);
        });

        _waits.Select(t => t.TotalSeconds).Should().Equal(new double[] { 1, 2, 4, 8, 16, 30, 30, 30, 1 },
            "the wait doubles to 30 s, and starts again at 1 s after the database came back");
    }

    [Fact]
    public async Task permanent_error_is_skipped_and_counted()
    {
        var topic = new FakeTopic(Topic, "A", "B", "C", "D");
        var log = new ListLog();
        var stats = new ConsumerRetryStats();
        var retry = Retry(topic, stats, log: log);
        var stored = new List<string>();

        await DrainAsync(topic, retry, r =>
        {
            if (r.Message.Value == "B") throw new PostgresException("insert violates foreign key constraint", "ERROR", "ERROR", "23503");
            if (r.Message.Value == "C") return Task.FromResult(false);   // unusable: the handler logged why
            stored.Add(r.Message.Value);
            return Task.FromResult(true);
        });

        stored.Should().Equal("A", "D");
        topic.Stored.Should().Equal(new long[] { 0, 1, 2, 3 }, "a bad record never stalls the partition");
        topic.Seeks.Should().BeEmpty();
        var s = stats.Snapshot("results")!;
        s.SkippedRecords.Should().Be(2);
        s.RetriedRecords.Should().Be(0);
        s.State.Should().Be(ConsumerRetryState.Ok);
        s.LastSkipped.Should().Contain($"{Topic}[0]@2");
        log.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Text.Contains($"{Topic}[0]@1") && l.Text.Contains("23503"));
    }

    [Fact]
    public async Task health_shows_waiting_for_database_while_retrying()
    {
        var now = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
        var topic = new FakeTopic(Topic, "A");
        var stats = new ConsumerRetryStats();
        var heartbeat = new ConsumerHeartbeat();
        var retry = Retry(topic, stats, heartbeat, clock: () => now);
        var record = topic.Next()!;

        (await retry.ProcessAsync(record, _ => throw Outage(), CancellationToken.None)).Should().Be(RecordOutcome.Retrying);
        var waiting = stats.Snapshot("results")!;
        waiting.State.Should().Be("WAITING_FOR_DATABASE");
        waiting.Attempt.Should().Be(1);
        waiting.WaitingSinceUtc.Should().Be(now);
        waiting.LastError.Should().Contain("Failed to connect").And.NotContain("hunter2");
        waiting.RetriedRecords.Should().Be(1);
        retry.Phase.Should().Be("WAITING_FOR_DATABASE");
        heartbeat.Get("results")!.Value.Phase.Should().Be("WAITING_FOR_DATABASE");
        stats.AnyWaiting.Should().BeTrue();

        now = now.AddSeconds(1);
        await retry.ProcessAsync(topic.Next()!, _ => throw Outage(), CancellationToken.None);
        stats.Snapshot("results")!.Should().Match<ConsumerRetrySnapshot>(s => s.Attempt == 2 && s.WaitingSinceUtc == now.AddSeconds(-1)
            && s.RetriedRecords == 1, "the same record again: attempt 2 of one wait");

        (await retry.ProcessAsync(topic.Next()!, _ => Task.FromResult(true), CancellationToken.None)).Should().Be(RecordOutcome.Stored);
        var ok = stats.Snapshot("results")!;
        ok.State.Should().Be("OK");
        ok.Attempt.Should().Be(0);
        ok.WaitingSinceUtc.Should().BeNull();
        ok.RetriedRecords.Should().Be(1);
        retry.Phase.Should().Be("CONSUMING");
        stats.AnyWaiting.Should().BeFalse();
    }

    [Fact]
    public async Task a_later_record_of_a_waiting_partition_is_never_processed()
    {
        // the seek back did not take (or old records were still queued): the next record of that partition must wait too
        var topic = new FakeTopic(Topic, "A", "B", "C");
        var settled = new List<long>();
        var retry = Retry(topic, settled: r => settled.Add(r.Offset.Value));
        var calls = 0;

        await retry.ProcessAsync(topic.Record(0), _ => throw Outage(), CancellationToken.None);
        (await retry.ProcessAsync(topic.Record(1), _ => { calls++; return Task.FromResult(true); }, CancellationToken.None))
            .Should().Be(RecordOutcome.Retrying);

        calls.Should().Be(0);
        topic.Stored.Should().BeEmpty();
        settled.Should().BeEmpty();
        topic.Seeks.Should().Equal(0L, 0L);
    }

    [Fact]
    public async Task a_waiting_record_gone_from_the_topic_is_given_up_and_counted()
    {
        // topic retention removed offsets 1..4 during a long outage: seeking to 1 lands on 5 every time
        var topic = new FakeTopic(Topic, "A", "B", "C", "D", "E", "F");
        var stats = new ConsumerRetryStats();
        var retry = Retry(topic, stats);
        await retry.ProcessAsync(topic.Record(1), _ => throw Outage(), CancellationToken.None);

        var outcomes = new List<RecordOutcome>();
        for (var i = 0; i < ConsumerDbRetry.GoneAfter; i++)
            outcomes.Add(await retry.ProcessAsync(topic.Record(5), _ => Task.FromResult(true), CancellationToken.None));

        outcomes.Should().Equal(Enumerable.Repeat(RecordOutcome.Retrying, ConsumerDbRetry.GoneAfter - 1).Append(RecordOutcome.Stored));
        topic.Stored.Should().Equal(5L);
        var s = stats.Snapshot("results")!;
        s.SkippedRecords.Should().Be(1);
        s.LastSkipped.Should().Contain("no longer in Kafka");
        s.State.Should().Be(ConsumerRetryState.Ok);
    }

    [Fact]
    public async Task shutdown_during_a_record_is_passed_on_and_nothing_is_stored()
    {
        var topic = new FakeTopic(Topic, "A");
        using var cts = new CancellationTokenSource();
        var retry = Retry(topic);
        var act = () => retry.ProcessAsync(topic.Next()!, _ => { cts.Cancel(); throw new IOException("reset while stopping"); }, cts.Token);
        await act.Should().ThrowAsync<IOException>();
        topic.Stored.Should().BeEmpty();
        retry.State.Waiting.Should().BeFalse();
    }
}

/// <summary>One partition of a topic: records in offset order; Seek moves the read position, as Kafka's does.</summary>
internal sealed class FakeTopic : IRecordCursor
{
    private readonly string _topic;
    private readonly List<string> _values;
    private long _position;

    public FakeTopic(string topic, params string[] values) { _topic = topic; _values = values.ToList(); }

    public List<long> Stored { get; } = new();
    public List<long> Seeks { get; } = new();

    public ConsumeResult<string, string>? Next() => _position < _values.Count ? Record(_position++) : null;

    public ConsumeResult<string, string> Record(long offset) => ConsumerRig.Record(_topic, 0, offset, _values[(int)offset]);

    public void StoreOffset(ConsumeResult<string, string> record) => Stored.Add(record.Offset.Value);

    public void Seek(TopicPartitionOffset offset)
    {
        Seeks.Add(offset.Offset.Value);
        _position = offset.Offset.Value;
    }
}

/// <summary>What the consumer tests build their records and hosted services from (Kafka and Postgres both unreachable).</summary>
internal static class ConsumerRig
{
    /// <summary>Nothing listens on port 1: opening a connection fails at once with a transient error.</summary>
    public const string UnreachableDb = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1;Pooling=false";

    public static Microsoft.Extensions.Options.IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions> Kafka =>
        Microsoft.Extensions.Options.Options.Create(new Traverse.CplmApi.Infrastructure.KafkaOptions { BootstrapServers = "127.0.0.1:1" });

    public static SingleMemberGuard Guard(ConsumerHeartbeat heartbeat) =>
        new(Microsoft.Extensions.Logging.Abstractions.NullLogger<SingleMemberGuard>.Instance, heartbeat, "127.0.0.1:1");

    public static ConsumeResult<string, string> Record(string topic, int partition, long offset, string? value) => new()
    {
        TopicPartitionOffset = new TopicPartitionOffset(topic, partition, offset),
        Message = new Message<string, string> { Key = "FIC-101", Value = value!, Timestamp = new Timestamp(DateTime.UtcNow) },
    };
}
