using System.Collections.Concurrent;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.BackgroundServices;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.4) - how far the in-process result consumer (CplmResultConsumerService) has got on the
/// gate-results topic: the last processed offset per partition. The consumer records each gate record after it has stored
/// its offset (persisted or deliberately skipped); the backfill monitor reads it to know the job's rows are in the table.
/// Thread-safe; a position never moves back (a rebalance replay of older offsets is ignored).
/// </summary>
public sealed class GateResultsPositions
{
    private readonly ConcurrentDictionary<int, long> _last = new();

    public void Record(int partition, long offset) => _last.AddOrUpdate(partition, offset, (_, previous) => Math.Max(previous, offset));

    /// <summary>A copy: partition -> last processed offset (a partition not seen since the start is absent).</summary>
    public IReadOnlyDictionary<int, long> Processed() => new Dictionary<int, long>(_last);

    /// <summary>
    /// True once every record below the end offsets has been processed: per partition, an end offset of 0 holds nothing,
    /// otherwise the last processed offset must have reached end - 1. (A trailing transaction marker can hold end - 1 back
    /// until the next live record is processed; the completion timeout bounds that.)
    /// </summary>
    public static bool Passed(IReadOnlyDictionary<int, long> endOffsets, IReadOnlyDictionary<int, long> processed) =>
        endOffsets.All(e => e.Value <= 0 || (processed.TryGetValue(e.Key, out var p) && p >= e.Value - 1));
}

/// <summary>The end offsets (high watermarks) of every partition of the gate-results topic (an interface so the flow tests run without Kafka).</summary>
public interface IGateResultsEndOffsets
{
    Task<IReadOnlyDictionary<int, long>> EndOffsetsAsync(CancellationToken ct);
}

/// <summary>Reads the high watermarks with a group-less consumer handle: it never subscribes or commits, so it never joins a group.</summary>
public sealed class KafkaGateResultsEndOffsets : IGateResultsEndOffsets, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly string _brokers;
    private readonly string _topic;
    private readonly Lazy<IConsumer<string, string>> _consumer;

    public KafkaGateResultsEndOffsets(IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions> kafka, IOptions<CplmOptions> cplm)
    {
        _brokers = kafka.Value.BootstrapServers;
        _topic = cplm.Value.GateResultsTopic;
        _consumer = new Lazy<IConsumer<string, string>>(() => new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = _brokers, GroupId = "traverse-cpa-cplm-backfill-end-offsets", EnableAutoCommit = false,
        }).Build());
    }

    public Task<IReadOnlyDictionary<int, long>> EndOffsetsAsync(CancellationToken ct) => Task.Run<IReadOnlyDictionary<int, long>>(() =>
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = _brokers }).Build();
        var topic = admin.GetMetadata(_topic, Timeout).Topics.SingleOrDefault(t => t.Topic == _topic);
        if (topic is null || topic.Error.Code != ErrorCode.NoError || topic.Partitions.Count == 0)
            throw new KafkaException(topic?.Error ?? new Error(ErrorCode.UnknownTopicOrPart));
        var ends = new Dictionary<int, long>();
        foreach (var p in topic.Partitions)
        {
            ct.ThrowIfCancellationRequested();
            ends[p.PartitionId] = _consumer.Value.QueryWatermarkOffsets(new TopicPartition(_topic, p.PartitionId), Timeout).High.Value;
        }
        return ends;
    }, ct);

    public void Dispose()
    {
        if (_consumer.IsValueCreated) _consumer.Value.Dispose();
    }
}
