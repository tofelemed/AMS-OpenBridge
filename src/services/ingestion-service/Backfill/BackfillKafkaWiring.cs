using System.Diagnostics;
using Confluent.Kafka;

namespace Traverse.IngestionService.Backfill;

/// <summary>Real Kafka sink: acks=all, idempotent, lz4 - the live producer's profile (CHG-228).
/// Blank bootstrap fails at construction, so a run never reads history it cannot publish.</summary>
public sealed class KafkaBackfillSink : IBackfillKafkaSink, IDisposable
{
    private readonly IProducer<string, string> _producer;

    public KafkaBackfillSink(IConfiguration config, ILogger<KafkaBackfillSink> logger)
    {
        var bootstrap = config["Kafka:BootstrapServers"];
        if (string.IsNullOrWhiteSpace(bootstrap))
            throw new InvalidOperationException("Kafka:BootstrapServers is not set; backfill cannot publish.");
        _producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = bootstrap,
            EnableIdempotence = true,
            Acks = Acks.All,
            MessageSendMaxRetries = 3,
            RetryBackoffMs = 1000,
            LingerMs = 5,
            CompressionType = CompressionType.Lz4,
        }).Build();
    }

    public Task ProduceAsync(string topic, Message<string, string> message, CancellationToken ct) =>
        _producer.ProduceAsync(topic, message, ct);

    public void Produce(string topic, Message<string, string> message, Action<Exception?> onDelivered)
    {
        while (true)
        {
            try
            {
                _producer.Produce(topic, message,
                    r => onDelivered(r.Error.IsError ? new KafkaException(r.Error) : null));
                return;
            }
            catch (ProduceException<string, string> ex) when (ex.Error.Code == ErrorCode.Local_QueueFull)
            {
                _producer.Poll(TimeSpan.FromMilliseconds(100)); // queue full: let deliveries drain, then retry
            }
        }
    }

    public Task FlushAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (_producer.Flush(TimeSpan.FromSeconds(60)) > 0)
            throw new TimeoutException("Kafka flush timed out with messages still queued.");
    }, ct);

    public void Dispose()
    {
        try { _producer.Flush(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        _producer.Dispose();
    }
}

public sealed class StopwatchBackfillClock : IBackfillClock
{
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    public TimeSpan Elapsed => _sw.Elapsed;
    public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
}

public static class BackfillKafkaWiring
{
    /// <summary>CHG-228: DI for the backfill publisher (one call from Program.cs).</summary>
    public static IServiceCollection AddBackfillPublisher(this IServiceCollection services)
    {
        services.AddSingleton<IBackfillKafkaSink, KafkaBackfillSink>();
        services.AddSingleton<IBackfillClock, StopwatchBackfillClock>();
        services.AddSingleton<IBackfillPublisher, BackfillSampleProducer>();
        return services;
    }
}
