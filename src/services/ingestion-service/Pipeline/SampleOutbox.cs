using Confluent.Kafka;

namespace Traverse.IngestionService.Pipeline;

/// <summary>
/// CHG-454: the samples between the 5 s grid and Kafka. The grid puts the samples of one tick in and goes on at once; one
/// task sends each tick as ONE batch and waits until Kafka confirmed every sample of it. (Sending one sample after the
/// other cost a round trip each, which limited a source to roughly 700 loops.)
///
/// Order: a tick holds at most one sample per loop, and the next tick is not sent before this one is confirmed, so a
/// loop's samples can never overtake each other. Refused samples are sent again first; a sample Kafka can never take is
/// given up and counted, so it cannot stop the others.
///
/// During a Kafka stall the samples wait here instead of being overwritten in the joiner. When more than the capacity
/// wait, the OLDEST ticks are dropped, counted and logged as an error; the hole they leave is reported once it has an end.
/// </summary>
public sealed class SampleOutbox
{
    private readonly ILoopSampleSink _sink;
    private readonly SubscriberStatus _status;
    private readonly int _capacity;
    private readonly RateLimitedLogger _log;
    private readonly TimeSpan _retryDelay;
    private readonly Action<long, long>? _onHole;

    private readonly object _gate = new();
    private readonly Queue<IReadOnlyList<LoopTuple>> _waiting = new();
    /// <summary>The samples of the batch being sent that Kafka has not confirmed yet.</summary>
    private readonly HashSet<LoopTuple> _sending = new(ReferenceEqualityComparer.Instance);
    private int _waitingCount;
    /// <summary>Per loop, the event time of its first dropped sample since the last tick was taken; and the same for the
    /// hole that ends with the tick being sent.</summary>
    private Dictionary<string, long> _dropped = NewHole(), _ending = NewHole();
    private static Dictionary<string, long> NewHole() => new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _wake = new(0);

    /// <param name="onHole">Dropped samples: from just before the first of them to the end of the tick that Kafka took
    /// next (event times).</param>
    public SampleOutbox(ILoopSampleSink sink, SubscriberStatus status, int capacity, ILogger logger, TimeSpan? retryDelay = null,
        Action<long, long>? onHole = null)
    {
        _sink = sink;
        _status = status;
        _capacity = capacity;
        _log = new RateLimitedLogger(logger);
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(2);
        _onHole = onHole;
    }

    /// <summary>Samples not confirmed by Kafka yet, waiting or on their way.</summary>
    public int Count { get { lock (_gate) return _waitingCount + _sending.Count; } }

    /// <summary>When the oldest unconfirmed sample was made (our clock); null when there is none.</summary>
    public long? OldestUnsentIngestMs
    {
        get
        {
            lock (_gate)
            {
                if (_sending.Count > 0) return _sending.Min(t => t.IngestTsMs);
                return _waiting.TryPeek(out var next) ? next[0].IngestTsMs : null;
            }
        }
    }

    /// <summary>Per loop, the event time of its first unconfirmed sample, dropped ones included. The loop-state store must not record a sample
    /// as emitted before Kafka has it, or a restart would not notice what was lost.</summary>
    public IReadOnlyDictionary<string, long> FirstUnsentEventTs()
    {
        lock (_gate)
        {
            var first = new Dictionary<string, long>(_ending, StringComparer.OrdinalIgnoreCase);   // older than what is sent
            foreach (var t in _sending) first.TryAdd(t.LoopId, t.EventTsMs);
            foreach (var (loop, ts) in _dropped) first.TryAdd(loop, ts);
            foreach (var tick in _waiting)
                foreach (var t in tick) first.TryAdd(t.LoopId, t.EventTsMs);   // oldest tick first
            return first;
        }
    }

    /// <summary>Takes the samples of one grid tick. Never waits.</summary>
    public void Enqueue(IReadOnlyList<LoopTuple> tick)
    {
        if (tick.Count == 0 || !_sink.Enabled) return;
        var dropped = 0;
        lock (_gate)
        {
            _waiting.Enqueue(tick);
            _waitingCount += tick.Count;
            while (_waitingCount + _sending.Count > _capacity && _waiting.Count > 1)
            {
                var oldest = _waiting.Dequeue();
                _waitingCount -= oldest.Count;
                dropped += oldest.Count;
                foreach (var t in oldest) _dropped.TryAdd(t.LoopId, t.EventTsMs);
            }
        }
        _wake.Release();
        if (dropped == 0) return;
        var total = Interlocked.Add(ref _status.SamplesDropped, dropped);
        IngestionMetrics.SamplesDropped(_status.Name, dropped);
        _log.Log("dropped", LogLevel.Error,
            "[{Name}] Kafka is not taking samples and more than {Capacity} are waiting: the oldest are dropped ({Total} since the start)",
            _status.Name, _capacity, total);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            await _wake.WaitAsync(ct);
            IReadOnlyList<LoopTuple> tick;
            lock (_gate)
            {
                if (!_waiting.TryDequeue(out var next)) continue;   // that tick was dropped
                tick = next;
                _waitingCount -= tick.Count;
                _sending.UnionWith(tick);
                (_ending, _dropped) = (_dropped, NewHole());
            }
            await SendAsync(tick, ct);
            EndHole(tick);
        }
    }

    /// <summary>The hole left by dropped ticks ends when Kafka has the next one.</summary>
    private void EndHole(IReadOnlyList<LoopTuple> confirmed)
    {
        Dictionary<string, long> hole;
        lock (_gate) (hole, _ending) = (_ending, NewHole());
        if (hole.Count > 0) _onHole?.Invoke(hole.Values.Min() - 1, confirmed.Max(t => t.EventTsMs));
    }

    /// <summary>True when everything was confirmed within the time limit.</summary>
    public async Task<bool> DrainAsync(TimeSpan limit)
    {
        for (var until = Environment.TickCount64 + (long)limit.TotalMilliseconds; Count > 0; await Task.Delay(20))
            if (Environment.TickCount64 >= until) return false;
        return true;
    }

    private async Task SendAsync(IReadOnlyList<LoopTuple> samples, CancellationToken ct)
    {
        while (true)
        {
            var errors = await Task.WhenAll(samples.Select(t => TrySendAsync(t, ct)));
            var refused = samples.Where((s, i) => errors[i] is { } e && !GiveUp(s, e)).ToList();
            if (refused.Count == 0) return;
            _log.Log("publish-fail", LogLevel.Error, "[{Name}] Kafka refused {Count} sample(s), sending them again: {Message}",
                _status.Name, refused.Count, errors.First(e => e is not null)!.Message);
            samples = refused;
            await Task.Delay(_retryDelay, ct);
        }
    }

    /// <summary>True when sending the sample again cannot help (it is too large, or not a valid record): it is dropped and counted.</summary>
    private bool GiveUp(LoopTuple sample, Exception error)
    {
        if (error is not KafkaException { Error.Code: ErrorCode.MsgSizeTooLarge or ErrorCode.InvalidMsg or ErrorCode.InvalidRecord
                or ErrorCode.Local_KeySerialization or ErrorCode.Local_ValueSerialization }) return false;
        lock (_gate) _sending.Remove(sample);
        Interlocked.Increment(ref _status.SamplesDropped);
        IngestionMetrics.SamplesDropped(_status.Name, 1);
        _log.Log("unsendable", LogLevel.Error, "[{Name}] Kafka cannot take a sample of loop {Loop}, it is dropped: {Message}",
            _status.Name, sample.LoopId, error.Message);
        return true;
    }

    /// <summary>Null when Kafka confirmed the sample.</summary>
    private async Task<Exception?> TrySendAsync(LoopTuple sample, CancellationToken ct)
    {
        try { await _sink.PublishTupleAsync(sample, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _status.KafkaFailures);
            IngestionMetrics.KafkaPublishFailure(_status.Name);
            return ex;
        }
        lock (_gate) _sending.Remove(sample);
        Interlocked.Increment(ref _status.TuplesEmitted);
        IngestionMetrics.TuplesEmitted(_status.Name);
        return null;
    }
}
