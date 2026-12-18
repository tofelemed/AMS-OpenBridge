using Confluent.Kafka;
using Microsoft.Extensions.Options;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>Loop types H2: where the binding projection (CHG-305) and the engine reseed (CHG-307) send their records.</summary>
public interface IInstrumentRecordSink
{
    /// <summary>Queues every record and waits once for delivery. Returns how many were delivered; never throws on a broker
    /// problem (logged): the database change is committed and a later republish recovers.</summary>
    Task<int> SendAsync(string topic, IReadOnlyList<KeyValuePair<string, string>> records, CancellationToken ct);
}

/// <summary>The Kafka implementation: one idempotent producer (acks all), created at the first send.</summary>
public sealed class InstrumentKafkaSink : IInstrumentRecordSink, IDisposable
{
    private readonly Lazy<IProducer<string, string>> _producer;
    private readonly ILogger<InstrumentKafkaSink> _logger;

    public InstrumentKafkaSink(IOptions<CpmRegistryOptions> registry, ILogger<InstrumentKafkaSink> logger)
    {
        _logger = logger;
        var servers = registry.Value.BootstrapServers;
        _producer = new Lazy<IProducer<string, string>>(() => new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = servers,
            EnableIdempotence = true,
            Acks = Acks.All,
            MessageSendMaxRetries = 3,
            RetryBackoffMs = 1000,
        }).Build());
    }

    public Task<int> SendAsync(string topic, IReadOnlyList<KeyValuePair<string, string>> records, CancellationToken ct)
    {
        if (records.Count == 0) return Task.FromResult(0);
        var delivered = 0;
        try
        {
            var producer = _producer.Value;
            foreach (var (key, value) in records)
            {
                ct.ThrowIfCancellationRequested();
                producer.Produce(topic, new Message<string, string> { Key = key, Value = value }, report =>
                {
                    if (report.Error.IsError) _logger.LogWarning("Could not send {Key} to {Topic}: {Reason}", report.Message.Key, topic, report.Error.Reason);
                    else Interlocked.Increment(ref delivered);
                });
            }
            producer.Flush(TimeSpan.FromSeconds(30));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sending {Count} record(s) to {Topic} did not complete", records.Count, topic);
        }
        return Task.FromResult(Volatile.Read(ref delivered));
    }

    public void Dispose()
    {
        if (_producer.IsValueCreated) _producer.Value.Dispose();
    }
}
