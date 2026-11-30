using Confluent.Kafka;

namespace Traverse.CplmApi.Services;

/// <summary>What became of one consumed record (CHG-238).</summary>
public enum RecordOutcome
{
    /// <summary>Persisted; its offset is stored.</summary>
    Stored,
    /// <summary>Deliberately skipped (not usable, or refused by the database for good): offset stored, counted, logged.</summary>
    Skipped,
    /// <summary>Not persisted: a transient database error, or an earlier record of its partition still waits. Offset NOT
    /// stored; the partition was sought back to the waiting record, which is read again after the back-off.</summary>
    Retrying,
}

/// <summary>The two consumer calls the retry makes (Kafka in production, a fake partition in the tests).</summary>
public interface IRecordCursor
{
    void StoreOffset(ConsumeResult<string, string> record);
    void Seek(TopicPartitionOffset offset);
}

public sealed class KafkaRecordCursor : IRecordCursor
{
    private readonly IConsumer<string, string> _consumer;
    public KafkaRecordCursor(IConsumer<string, string> consumer) => _consumer = consumer;
    public void StoreOffset(ConsumeResult<string, string> record) => _consumer.StoreOffset(record);
    public void Seek(TopicPartitionOffset offset) => _consumer.Seek(offset);
}

/// <summary>
/// CHG-238 (v2.10.1) - the shared record step of every cplm-api Postgres consumer (results, frames, conditions, response,
/// evidence, health mirror, config ACKs, evaluation status).
/// Their loops used to leave a failed record's offset unstored but read on: the next record's stored offset passed it, so a
/// Postgres outage (or any transient error) lost rows for good. Now, per record:
/// <list type="bullet">
/// <item>persisted: store the offset, then <c>settled</c> (the result consumer's gate position);</item>
/// <item>TRANSIENT database error (<see cref="DbErrorClassifier"/>): offset NOT stored, the partition sought back to the
/// record, wait (1 s doubling to 30 s, beating the heartbeat as WAITING_FOR_DATABASE), and the record is read again - until
/// it is stored. Consume keeps being called between tries, so the group membership never times out;</item>
/// <item>PERMANENT error, or the handler returned false (record not usable): skipped - offset stored, counted, logged with
/// the record's topic, partition, offset and key - so one bad record never stalls its partition.</item>
/// </list>
/// A partition with a waiting record processes nothing past it: a later record of that partition (the seek did not take,
/// or records were still queued) is not handed to the handler, and the partition is sought back again. If the waiting record
/// is gone from the topic (retention passed it during a long outage, so Kafka resumes at the earliest offset left), the same
/// later offset comes back each time: after <see cref="GoneAfter"/> sightings the gap is logged, counted as skipped and
/// reading goes on. Shutdown (the token cancelled) passes any error on with nothing stored.
/// Fix round 1 (review M-1): a partition revoked or lost, or missing from a fresh assignment, no longer waits here (Kafka
/// resumes it from its committed offset, never past the waiting record); wire the callbacks with
/// <see cref="ConsumerRebalance.WithRetryRebalance"/>. Review M-4: a record that waits more than <see cref="StallAfter"/> or
/// <see cref="StallAttempts"/> tries is STALLED - a Warning naming it, repeated every <see cref="StallWarnEvery"/>, and
/// stalledRecord / stalledSinceUtc on /health.
/// One instance per consumer, called from its single consume loop only - the rebalance callbacks run inside Consume on that
/// same thread (not thread-safe; the state it writes is).
/// </summary>
public sealed class ConsumerDbRetry
{
    public const string WaitingPhase = ConsumerRetryState.WaitingForDatabase;
    public const string ConsumingPhase = "CONSUMING";
    /// <summary>Sightings of the same later offset after which a waiting record counts as gone from the topic.</summary>
    public const int GoneAfter = 3;
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    /// <summary>/health calls a consumer silent for 60 s STALLED: a long wait beats at least this often.</summary>
    private static readonly TimeSpan BeatEvery = TimeSpan.FromSeconds(5);
    private const int Snippet = 160;
    /// <summary>Review M-4: a record that has waited longer than this, or more than <see cref="StallAttempts"/> tries, is stalled.</summary>
    public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(5);
    public const int StallAttempts = 10;
    /// <summary>A stalled record is warned about once, then again at this interval.</summary>
    public static readonly TimeSpan StallWarnEvery = TimeSpan.FromMinutes(10);

    private readonly string _name;
    private readonly IRecordCursor _cursor;
    private readonly ILogger _logger;
    private readonly ConsumerHeartbeat? _heartbeat;
    private readonly Action<ConsumeResult<string, string>>? _settled;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<TopicPartition, Waiting> _waiting = new();

    /// <param name="settled">Called after a record's offset is stored (Stored or Skipped), never for a waiting record.</param>
    /// <param name="wait">The back-off wait (tests); default: Task.Delay in slices that beat the heartbeat.</param>
    public ConsumerDbRetry(string name, IRecordCursor cursor, ILogger logger, ConsumerHeartbeat? heartbeat = null,
        ConsumerRetryStats? stats = null, Action<ConsumeResult<string, string>>? settled = null,
        Func<TimeSpan, CancellationToken, Task>? wait = null, Func<DateTimeOffset>? clock = null)
    {
        _name = name;
        _cursor = cursor;
        _logger = logger;
        _heartbeat = heartbeat;
        _settled = settled;
        _wait = wait ?? BeatingDelayAsync;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        State = (stats ?? new ConsumerRetryStats()).For(name, clock);
    }

    /// <summary>Review M-1: partitions revoked or lost no longer wait here - wherever they are assigned next, Kafka resumes them
    /// from their committed offset, which is never past the waiting record.</summary>
    public void Forget(IEnumerable<TopicPartition> partitions)
    {
        foreach (var tp in partitions)
            if (_waiting.TryGetValue(tp, out var w)) Drop(tp, w);
        if (_waiting.Count == 0 && State.Waiting) State.OnRecovered();
    }

    /// <summary>A fresh assignment (eager rebalance, the default these consumers use: the list is the whole new set): a waiting
    /// partition not in it is forgotten.</summary>
    public void OnAssigned(IEnumerable<TopicPartition> assigned)
    {
        var held = assigned.ToHashSet();
        Forget(_waiting.Keys.Where(tp => !held.Contains(tp)).ToList());
    }

    /// <summary>This consumer's /health entry.</summary>
    public ConsumerRetryState State { get; }

    /// <summary>The heartbeat phase the loop reports: WAITING_FOR_DATABASE while a record waits, else CONSUMING.</summary>
    public string Phase => State.Waiting ? WaitingPhase : ConsumingPhase;

    /// <summary>The wait before try n+1 of a wait (n = 1 is the first retry): 1 s, 2 s, 4 s, 8 s, 16 s, then 30 s.</summary>
    public static TimeSpan Backoff(int attempt)
    {
        var seconds = FirstBackoff.TotalSeconds * Math.Pow(2, Math.Clamp(attempt, 1, 16) - 1);
        return TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, seconds));
    }

    /// <summary>One consumed record. <paramref name="persist"/> stores it: true = stored, false = not usable (the handler
    /// logged why; skipped and counted here); an exception is judged by <see cref="DbErrorClassifier"/>.</summary>
    public async Task<RecordOutcome> ProcessAsync(ConsumeResult<string, string> record, Func<CancellationToken, Task<bool>> persist,
        CancellationToken ct)
    {
        var tp = record.TopicPartition;
        if (_waiting.TryGetValue(tp, out var w) && record.Offset.Value > w.Offset && !GivenUp(record, tp, w))
            return RecordOutcome.Retrying;

        bool usable;
        try { usable = await persist(ct); }
        catch (Exception) when (ct.IsCancellationRequested) { throw; }   // stopping: nothing stored, read again after the restart
        catch (Exception ex) when (DbErrorClassifier.IsTransient(ex))
        {
            await WaitForDatabaseAsync(record, tp, ex, ct);
            return RecordOutcome.Retrying;
        }
        catch (Exception ex)
        {
            var error = DbErrorClassifier.Describe(ex);
            _logger.LogError(ex, "{Consumer}: record {Record} (key {Key}) SKIPPED - refused for good ({Error}); offset stored. Payload: {Payload}",
                _name, Identity(record), record.Message?.Key, error, Cut(record.Message?.Value));
            State.OnSkipped($"{Identity(record)}: {error}");
            Settle(record, tp);
            return RecordOutcome.Skipped;
        }
        if (!usable)
        {
            _logger.LogWarning("{Consumer}: record {Record} (key {Key}) skipped as not usable; offset stored. Payload: {Payload}",
                _name, Identity(record), record.Message?.Key, Cut(record.Message?.Value));
            State.OnSkipped($"{Identity(record)}: not usable");
            Settle(record, tp);
            return RecordOutcome.Skipped;
        }
        Settle(record, tp);
        return RecordOutcome.Stored;
    }

    /// <summary>A later record of a partition whose record waits. False: seek back again (handled). True: the waiting record
    /// is gone from the topic - the gap is logged and counted, and this record is processed.</summary>
    private bool GivenUp(ConsumeResult<string, string> record, TopicPartition tp, Waiting w)
    {
        var seen = record.Offset.Value == w.LastLater ? w.LaterSeen + 1 : 1;
        if (seen < GoneAfter)
        {
            _waiting[tp] = w with { LastLater = record.Offset.Value, LaterSeen = seen };
            _logger.LogDebug("{Consumer}: {Record} read while offset {Waiting} waits; seeking back", _name, Identity(record), w.Offset);
            SeekBack(new TopicPartitionOffset(tp, w.Offset));
            return false;
        }
        var gap = $"{tp.Topic}[{tp.Partition.Value}] offsets {w.Offset} to {record.Offset.Value - 1}";
        _logger.LogError("{Consumer}: {Gap} are no longer in Kafka (topic retention passed them while the database was unavailable); LOST, reading on from offset {Offset}",
            _name, gap, record.Offset.Value);
        State.OnSkipped($"{gap}: no longer in Kafka (topic retention)");
        Drop(tp, w);
        if (_waiting.Count == 0) State.OnRecovered();
        return true;
    }

    private async Task WaitForDatabaseAsync(ConsumeResult<string, string> record, TopicPartition tp, Exception ex, CancellationToken ct)
    {
        var now = _clock();
        var again = _waiting.TryGetValue(tp, out var previous) && previous.Offset == record.Offset.Value;
        var waiting = again ? previous with { LastLater = -1, LaterSeen = 0, Tries = previous.Tries + 1 }
                            : new Waiting(record.Offset.Value, -1, 0, now, 1, null);
        var attempt = State.OnTransient(DbErrorClassifier.Describe(ex), newRecord: !again);
        _waiting[tp] = WarnIfStalled(record, waiting, now, ex);
        var delay = Backoff(attempt);
        if (attempt == 1 || attempt % 10 == 0)
            _logger.LogWarning(ex, "{Consumer}: database unavailable for {Record} (attempt {Attempt}); offset NOT stored, read again in {Delay}",
                _name, Identity(record), attempt, delay);
        else
            _logger.LogDebug("{Consumer}: database still unavailable for {Record} (attempt {Attempt}): {Error}",
                _name, Identity(record), attempt, DbErrorClassifier.Describe(ex));
        SeekBack(record.TopicPartitionOffset);
        _heartbeat?.Report(_name, WaitingPhase);
        await _wait(delay, ct);
    }

    private void Settle(ConsumeResult<string, string> record, TopicPartition tp)
    {
        try { _cursor.StoreOffset(record); }
        catch (KafkaException ex)
        {
            // the partition was taken away (rebalance): it resumes from its committed offset and this record comes again;
            // every write behind these consumers is idempotent, so a second pass rewrites the same row
            _logger.LogWarning(ex, "{Consumer}: offset of {Record} not stored (partition no longer assigned); it is read again", _name, Identity(record));
        }
        if (_waiting.TryGetValue(tp, out var w) && w.Offset <= record.Offset.Value) Drop(tp, w);
        if (_waiting.Count == 0 && State.Waiting) State.OnRecovered();
        _settled?.Invoke(record);
    }

    /// <summary>Review M-4: past the stall limit, a Warning naming the record - once, then every 10 minutes - and /health shows
    /// it (stalledRecord, stalledSinceUtc = when it first waited). Its consumer is held: every other record waits behind it.</summary>
    private Waiting WarnIfStalled(ConsumeResult<string, string> record, Waiting w, DateTimeOffset now, Exception ex)
    {
        if (w.Tries <= StallAttempts && now - w.Since <= StallAfter) return w;
        if (w.WarnedAt is { } last && now - last < StallWarnEvery) return w;
        State.OnStalled(Identity(record), w.Since);
        _logger.LogWarning("{Consumer}: record {Record} is STALLED - it has waited {Minutes:F0} min over {Tries} tries for the database, and the consumer holds its partition until it is stored. Last error: {Error}",
            _name, Identity(record), (now - w.Since).TotalMinutes, w.Tries, DbErrorClassifier.Describe(ex));
        return w with { WarnedAt = now };
    }

    /// <summary>The partition no longer waits on <paramref name="w"/> (stored, skipped, gone, or no longer held).</summary>
    private void Drop(TopicPartition tp, Waiting w)
    {
        _waiting.Remove(tp);
        State.ClearStalled($"{tp.Topic}[{tp.Partition.Value}]@{w.Offset}");
    }

    private void SeekBack(TopicPartitionOffset to)
    {
        try { _cursor.Seek(to); }
        catch (KafkaException ex)
        {
            // not assigned any more: the partition restarts from its committed offset, never past the waiting record
            _logger.LogWarning(ex, "{Consumer}: seek back to {Offset} failed; the partition resumes from its committed offset", _name, to);
        }
    }

    private async Task BeatingDelayAsync(TimeSpan delay, CancellationToken ct)
    {
        for (var left = delay; left > TimeSpan.Zero; left -= BeatEvery)
        {
            _heartbeat?.Report(_name, WaitingPhase);
            await Task.Delay(left < BeatEvery ? left : BeatEvery, ct);
        }
    }

    private static string Identity(ConsumeResult<string, string> r) => $"{r.Topic}[{r.Partition.Value}]@{r.Offset.Value}";

    private static string? Cut(string? value) => value is null || value.Length <= Snippet ? value : value[..Snippet] + "…";

    /// <summary>The record a partition waits on, the later offset last read instead of it (with how often in a row), and since
    /// when, over how many tries, and when it was last warned about as stalled.</summary>
    private readonly record struct Waiting(long Offset, long LastLater, int LaterSeen, DateTimeOffset Since, int Tries, DateTimeOffset? WarnedAt);
}

/// <summary>CHG-238 (review M-1): the rebalance callbacks every retrying consumer registers - the sole-member check on
/// assignment, and the retry's waiting partitions kept in step with what this member holds. The Action handlers keep
/// Confluent's automatic assign / unassign, as before.</summary>
public static class ConsumerRebalance
{
    /// <param name="retry">Read at callback time (the retry is built after the consumer it wraps).</param>
    public static ConsumerBuilder<string, string> WithRetryRebalance(this ConsumerBuilder<string, string> builder,
        Action<List<TopicPartition>> verifyAssigned, Func<ConsumerDbRetry?> retry) => builder
        .SetPartitionsAssignedHandler((_, parts) => { verifyAssigned(parts); retry()?.OnAssigned(parts); })
        .SetPartitionsRevokedHandler((_, parts) => retry()?.Forget(parts.Select(p => p.TopicPartition)))
        .SetPartitionsLostHandler((_, parts) => retry()?.Forget(parts.Select(p => p.TopicPartition)));
}
