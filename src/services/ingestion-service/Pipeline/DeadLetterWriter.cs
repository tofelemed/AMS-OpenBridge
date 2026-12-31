using System.Threading.Channels;

namespace Traverse.IngestionService.Pipeline;

/// <summary>
/// CHG-454: writes dead letters to Kafka behind the message path. Waiting for Kafka to confirm each one, with a single
/// consumer, limited ingestion to about 137 messages a second and made the plant's data minutes late (30 Dec 2026).
/// <see cref="Write"/> never waits: when Kafka cannot keep up the record is dropped and counted.
/// </summary>
public sealed class DeadLetterWriter : IAsyncDisposable
{
    private const int BatchSize = 500;
    private readonly ILoopSampleSink _sink;
    private readonly SubscriberStatus _status;
    private readonly RateLimitedLogger _log;
    private readonly Channel<(string Key, DeadLetterRecord Record)> _queue;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;

    public DeadLetterWriter(ILoopSampleSink sink, SubscriberStatus status, int capacity, ILogger logger)
    {
        _sink = sink;
        _status = status;
        _log = new RateLimitedLogger(logger);
        _queue = Channel.CreateBounded<(string, DeadLetterRecord)>(new BoundedChannelOptions(capacity) { SingleReader = true });
        _pump = Task.Run(PumpAsync);
    }

    public int Waiting => _queue.Reader.Count;

    public void Write(string key, DeadLetterRecord record)
    {
        if (!_sink.Enabled || _queue.Writer.TryWrite((key, record))) return;
        Dropped(1);
        _log.Log("dlq-full", LogLevel.Error, "[{Name}] dead letters are dropped: Kafka is not taking them", _status.Name);
    }

    private async Task PumpAsync()
    {
        var batch = new List<Task<Exception?>>(BatchSize);
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_stop.Token))
            {
                while (batch.Count < BatchSize && _queue.Reader.TryRead(out var letter)) batch.Add(SendAsync(letter.Key, letter.Record));
                var errors = (await Task.WhenAll(batch)).Where(e => e is not null).ToList();
                batch.Clear();
                if (errors.Count == 0) continue;
                Dropped(errors.Count);
                _log.Log("dlq-fail", LogLevel.Error, "[{Name}] {Count} dead letter(s) not written: {Message}",
                    _status.Name, errors.Count, errors[0]!.Message);
            }
        }
        catch (OperationCanceledException) { /* stopped while Kafka was not answering */ }
    }

    /// <summary>Null when Kafka confirmed it. A dead-letter outage must never stop ingestion, so an error is only counted.</summary>
    private async Task<Exception?> SendAsync(string key, DeadLetterRecord record)
    {
        try { await _sink.PublishDeadLetterAsync(key, record, _stop.Token); return null; }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _status.KafkaFailures);
            IngestionMetrics.KafkaPublishFailure(_status.Name);
            return ex;
        }
    }

    private void Dropped(int count)
    {
        Interlocked.Add(ref _status.DeadLettersDropped, count);
        IngestionMetrics.DeadLettersDropped(_status.Name, count);
    }

    /// <summary>Writes what is waiting, for at most two seconds.</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await Task.WhenAny(_pump, Task.Delay(TimeSpan.FromSeconds(2)));
        _stop.Cancel();
        await _pump;
    }
}
