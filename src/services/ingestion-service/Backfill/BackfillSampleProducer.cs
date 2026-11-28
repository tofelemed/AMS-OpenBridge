using Confluent.Kafka;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>Kafka seam, faked in tests. Messages are produced as given (timestamp left to the producer).</summary>
public interface IBackfillKafkaSink
{
    /// <summary>Awaited produce (run events: rare, must be acknowledged).</summary>
    Task ProduceAsync(string topic, Message<string, string> message, CancellationToken ct);

    /// <summary>Queued produce for the sample stream; onDelivered gets null on success or the delivery error.</summary>
    void Produce(string topic, Message<string, string> message, Action<Exception?> onDelivered);

    /// <summary>Waits until every queued message is acknowledged; throws on timeout.</summary>
    Task FlushAsync(CancellationToken ct);
}

/// <summary>Time seam for the rate limiter, faked in tests.</summary>
public interface IBackfillClock
{
    TimeSpan Elapsed { get; }
    Task DelayAsync(TimeSpan delay, CancellationToken ct);
}

public interface IBackfillPublisher
{
    /// <summary>Queues the sample (paced, not acknowledged yet). Throws if an earlier delivery failed.</summary>
    Task PublishAsync(LoopTuple tuple, CancellationToken ct);

    /// <summary>Awaited, acknowledged publish of one run event.</summary>
    Task PublishRunEventAsync(BackfillRunEvent evt, CancellationToken ct);

    /// <summary>CONTRACT for the runner (Task 1.5): call at every chunk (loop-hour) boundary, BEFORE moving the
    /// resume cursor. Returns once everything published so far is acknowledged; throws if any delivery failed,
    /// so a cursor never moves past samples Kafka did not accept.</summary>
    Task FlushAsync(CancellationToken ct);
}

/// <summary>
/// CHG-228: publishes backfill samples (traverse.cpa.loop.samples.backfill.v1, key = loop id) and run events
/// (traverse.cpa.backfill.runs.v1, key = backfill id). The Kafka record timestamp is NEVER set from the sample's
/// time: Kafka deletes by record time, so a 3-day-old sample on a 3-day topic would vanish at the next segment
/// roll. The sample time stays in event_ts_ms. Publishing is paced by a token bucket (Backfill:MaxSamplesPerSecond)
/// that banks at most ~10 ms of idle time, so a later run is paced like the first. Thread-safe.
/// </summary>
public sealed class BackfillSampleProducer : IBackfillPublisher
{
    private const int DefaultRate = 5000;
    private readonly IBackfillKafkaSink _sink;
    private readonly IBackfillClock _clock;
    private readonly string _samplesTopic;
    private readonly string _runsTopic;
    private readonly int _rate;
    private readonly double _cap;       // max banked tokens (~10 ms) and the smallest wait step
    private readonly object _gate = new();
    private double _tokens;
    private TimeSpan _last;
    private Exception? _deliveryError;

    /// <param name="samplesPerSecond">CHG-228 Task 1.7: a rate of its own instead of Backfill:MaxSamplesPerSecond (the
    /// late-sample router's instance paces with LateRouting:MaxSamplesPerSecond, so router plus runner stays bounded).</param>
    public BackfillSampleProducer(IConfiguration config, IBackfillKafkaSink sink, IBackfillClock clock,
        int? samplesPerSecond = null)
    {
        _sink = sink;
        _clock = clock;
        var live = Cfg(config["Kafka:LoopSamplesTopic"], "traverse.cpa.loop.samples.v1");
        _samplesTopic = Cfg(config["Kafka:BackfillSamplesTopic"], "traverse.cpa.loop.samples.backfill.v1");
        _runsTopic = Cfg(config["Kafka:BackfillRunsTopic"], "traverse.cpa.backfill.runs.v1");
        if (_samplesTopic == live)
            throw new InvalidOperationException(
                $"Kafka:BackfillSamplesTopic must not be the live samples topic '{live}'.");
        if (_runsTopic == live || _runsTopic == _samplesTopic)
            throw new InvalidOperationException(
                $"Kafka:BackfillRunsTopic '{_runsTopic}' must differ from the live and backfill samples topics.");
        _rate = samplesPerSecond is > 0 ? samplesPerSecond.Value
            : int.TryParse(config["Backfill:MaxSamplesPerSecond"], out var r) && r > 0 ? r : DefaultRate;
        _cap = Math.Max(1, _rate / 100);
        _last = clock.Elapsed;
    }

    private static string Cfg(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    public async Task PublishAsync(LoopTuple tuple, CancellationToken ct)
    {
        ThrowIfDeliveryFailed();
        var wait = Reserve();
        if (wait > TimeSpan.Zero) await _clock.DelayAsync(wait, ct);
        _sink.Produce(_samplesTopic, new Message<string, string> { Key = tuple.LoopId, Value = tuple.ToJson() },
            e => { if (e is not null) Interlocked.CompareExchange(ref _deliveryError, e, null); });
    }

    /// <summary>Takes one token. Debt is repaid by the time the caller sleeps, so it is not reset after the
    /// wait; a debt below one step (~10 ms) is not slept and is paid with the next wait.</summary>
    private TimeSpan Reserve()
    {
        lock (_gate)
        {
            var now = _clock.Elapsed;
            _tokens = Math.Min(_cap, _tokens + (now - _last).TotalSeconds * _rate);
            _last = now;
            _tokens -= 1;
            return -_tokens >= _cap ? TimeSpan.FromSeconds(-_tokens / _rate) : TimeSpan.Zero;
        }
    }

    public Task PublishRunEventAsync(BackfillRunEvent evt, CancellationToken ct) =>
        _sink.ProduceAsync(_runsTopic,
            new Message<string, string> { Key = evt.BackfillId.ToString(), Value = evt.ToJson() }, ct);

    public async Task FlushAsync(CancellationToken ct)
    {
        await _sink.FlushAsync(ct);
        ThrowIfDeliveryFailed(clear: true);
    }

    private void ThrowIfDeliveryFailed(bool clear = false)
    {
        var e = clear ? Interlocked.Exchange(ref _deliveryError, null) : Volatile.Read(ref _deliveryError);
        if (e is not null)
            throw new InvalidOperationException("A backfill sample was not delivered to Kafka: " + e.Message, e);
    }
}
