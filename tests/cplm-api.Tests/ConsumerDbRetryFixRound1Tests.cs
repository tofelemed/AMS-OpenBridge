// CHG-238 fix round 1 (review M-1, M-4): a partition taken away no longer counts as waiting, and one record that keeps
// waiting is reported as stalled - a Warning once past 5 minutes or 10 attempts, then every 10 minutes - with stalledSince
// on /health. No Kafka, no database.
using Confluent.Kafka;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Tests.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class ConsumerDbRetryFixRound1Tests
{
    private const string Topic = "traverse.cpa.clpm.gate.results.v1";
    private DateTimeOffset _now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    private readonly ConsumerRetryStats _stats = new();
    private readonly ListLog _log = new();

    private ConsumerDbRetry Retry(FakeTopic topic) =>
        new("results", topic, _log, stats: _stats, wait: (_, _) => Task.CompletedTask, clock: () => _now);

    private static Task<bool> Down(CancellationToken _) => throw ConsumerDbRetryTests.Outage();

    [Fact]
    public async Task a_revoked_waiting_partition_no_longer_counts_as_waiting()
    {
        var topic = new FakeTopic(Topic, "A", "B", "C");
        var retry = Retry(topic);
        await retry.ProcessAsync(topic.Record(1), Down, CancellationToken.None);
        _stats.AnyWaiting.Should().BeTrue();

        retry.Forget(new[] { new TopicPartition(Topic, 0) });

        _stats.AnyWaiting.Should().BeFalse("/health must not say Degraded / WAITING for a partition this member no longer holds");
        _stats.Snapshot("results")!.State.Should().Be(ConsumerRetryState.Ok);
        // the partition comes back from its committed offset: a later record is no longer held back by the old wait
        (await retry.ProcessAsync(topic.Record(2), _ => Task.FromResult(true), CancellationToken.None)).Should().Be(RecordOutcome.Stored);
    }

    [Fact]
    public async Task a_fresh_assignment_forgets_only_the_waiting_partitions_it_does_not_hold()
    {
        var topic = new FakeTopic(Topic, "A");
        var retry = Retry(topic);
        await retry.ProcessAsync(topic.Record(0), Down, CancellationToken.None);

        retry.OnAssigned(new[] { new TopicPartition(Topic, 0), new TopicPartition(Topic, 1) });
        _stats.AnyWaiting.Should().BeTrue("partition 0 is still held, its record still waits");

        retry.OnAssigned(new[] { new TopicPartition(Topic, 1) });
        _stats.AnyWaiting.Should().BeFalse();
    }

    [Fact]
    public async Task a_record_waiting_past_5_minutes_is_warned_once_then_every_10_minutes()
    {
        var topic = new FakeTopic(Topic, "A");
        var retry = Retry(topic);
        var started = _now;
        var record = topic.Record(0);
        int Stalls() => _log.Lines.Count(l => l.Level == LogLevel.Warning && l.Text.Contains("STALLED"));

        foreach (var minutes in new[] { 0, 2, 4 })
        {
            _now = started.AddMinutes(minutes);
            await retry.ProcessAsync(record, Down, CancellationToken.None);
        }
        Stalls().Should().Be(0, "4 minutes and 3 attempts are within the limits");
        _stats.Snapshot("results")!.StalledSinceUtc.Should().BeNull();

        _now = started.AddMinutes(6);
        await retry.ProcessAsync(record, Down, CancellationToken.None);
        Stalls().Should().Be(1);
        _log.Lines.Should().Contain(l => l.Text.Contains("STALLED") && l.Text.Contains($"{Topic}[0]@0"));
        var stalled = _stats.Snapshot("results")!;
        stalled.StalledSinceUtc.Should().Be(started, "stalled since the record first waited");
        stalled.StalledRecord.Should().Be($"{Topic}[0]@0");

        _now = started.AddMinutes(12);
        await retry.ProcessAsync(record, Down, CancellationToken.None);
        Stalls().Should().Be(1, "the next warning comes 10 minutes after the first");

        _now = started.AddMinutes(16);
        await retry.ProcessAsync(record, Down, CancellationToken.None);
        Stalls().Should().Be(2);

        (await retry.ProcessAsync(record, _ => Task.FromResult(true), CancellationToken.None)).Should().Be(RecordOutcome.Stored);
        _stats.Snapshot("results")!.Should().Match<ConsumerRetrySnapshot>(s => s.StalledSinceUtc == null && s.StalledRecord == null);
    }

    [Fact]
    public async Task a_record_failing_more_than_10_times_is_stalled_even_within_5_minutes()
    {
        var topic = new FakeTopic(Topic, "A");
        var retry = Retry(topic);
        for (var i = 0; i < ConsumerDbRetry.StallAttempts; i++)
            await retry.ProcessAsync(topic.Record(0), Down, CancellationToken.None);
        _stats.Snapshot("results")!.StalledSinceUtc.Should().BeNull();

        await retry.ProcessAsync(topic.Record(0), Down, CancellationToken.None);

        _stats.Snapshot("results")!.StalledSinceUtc.Should().Be(_now);
        _log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Warning && l.Text.Contains("STALLED"));
    }
}
