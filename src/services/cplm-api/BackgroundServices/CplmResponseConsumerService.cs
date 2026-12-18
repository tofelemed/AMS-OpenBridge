// v2.5 Task 2B.2: consumes G12 results (traverse.cpa.clpm.response.results.v1) into the
// response tables through ResponseResultStore. Own consumer group (single member, static
// membership); offsets stored only after the rows are written, so a DB outage replays instead
// of skipping. Verbatim persistence: nothing is recomputed here.
// CHG-235 (data-gap backfill, ruling 28 Nov): the same group also reads traverse.cpa.clpm.response.results.backfill.v1, the
// recalculation's own topic (recalculated events never travel on the live one); misplaced records are dropped and counted.
// CHG-238: the loop used to leave a failed record's offset unstored but read on, so the next stored offset passed it (lost).
// Every record now runs through ConsumerDbRetry: a transient database error seeks back and retries it until stored (the
// write is one transaction, idempotent on event_id); a permanent one is skipped and counted.
// CHG-293 (loop types Phase 3): the same live topic also carries the cascade pair records (record_kind CASCADE_PAIR_RESPONSE),
// which the store routes to CascadePairStore. They are live-only: one on the backfill topic is a misplaced live record,
// dropped and counted whatever its purpose.
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Structures;

namespace Traverse.CplmApi.BackgroundServices;

public sealed class CplmResponseConsumerService : BackgroundService
{
    public const string ConsumerName = "response";
    private readonly ILogger<CplmResponseConsumerService> _logger;
    private readonly CplmOptions _options;
    private readonly IConsumer<string, string> _consumer;
    private readonly ConsumerHeartbeat _heartbeat;
    private readonly SingleMemberGuard _guard;
    private readonly ResponseResultStore _store;
    private readonly BackfillTopicGuard _topics;
    private readonly ConsumerDbRetry _retry;

    public CplmResponseConsumerService(
        ILogger<CplmResponseConsumerService> logger,
        IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions> kafkaOptions,
        IOptions<CplmOptions> cplmOptions,
        ConsumerHeartbeat heartbeat,
        SingleMemberGuard guard,
        ResponseResultStore store,
        Traverse.CplmApi.Services.Backfill.BackfillTopicDrops? drops = null,   // CHG-235 (final review, minor 8)
        ConsumerRetryStats? retryStats = null)                                  // CHG-238: /health database state
    {
        _logger = logger;
        _options = cplmOptions.Value;
        _heartbeat = heartbeat;
        _guard = guard;
        _store = store;
        _topics = new BackfillTopicGuard(ConsumerName, _options.ResponseTopic, _options.ResponseBackfillTopic, logger, drops);
        var group = _options.ConsumerGroupId.Replace("-results", "") + "-response";
        _consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = kafkaOptions.Value.BootstrapServers,
            GroupId = group,
            GroupInstanceId = group + "-sole",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = true,
            EnableAutoOffsetStore = false,
        })
        // CHG-238 (review M-1): the sole-member check plus the retry's waiting partitions on assign / revoke / lost
            .WithRetryRebalance(parts => _guard.VerifySoleMembership(ConsumerName, parts), () => _retry)
        .Build();
        _retry = new ConsumerDbRetry(ConsumerName, new KafkaRecordCursor(_consumer), logger, heartbeat, retryStats);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        // CHG-235 (ruling 28 Nov): the live topic and the recalculation's own topic, in this one single-member group
        _consumer.Subscribe(_topics.Topics);
        _logger.LogInformation("CplmResponseConsumerService subscribed to {Topics}", string.Join(", ", _topics.Topics));
        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat.Report(ConsumerName, _retry.Phase);   // CHG-238: CONSUMING or WAITING_FOR_DATABASE
            try
            {
                var result = _consumer.Consume(TimeSpan.FromMilliseconds(500));
                if (result is null) continue;
                await HandleAsync(result, stoppingToken);
            }
            catch (ConsumeException ex) { _logger.LogError(ex, "Kafka consume error in CplmResponseConsumerService"); }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in the response consume loop");
                try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
        _consumer.Close();
    }

    /// <summary>CHG-238: one consumed record through the shared retry (the loop's step; tests call it). An unparseable record
    /// is skipped and counted by the retry, with its offset.</summary>
    internal async Task<RecordOutcome> HandleAsync(ConsumeResult<string, string> result, CancellationToken ct)
    {
        var outcome = await _retry.ProcessAsync(result, c => string.IsNullOrWhiteSpace(result.Message.Value)
            ? Task.FromResult(true)
            : ApplyAsync(_store, _topics, result.Topic, result.Message.Value, c), ct);
        if (outcome == RecordOutcome.Stored)
            _heartbeat.ReportLag(ConsumerName, (long)(DateTimeOffset.UtcNow - result.Message.Timestamp.UtcDateTime).TotalMilliseconds);
        return outcome;
    }

    /// <summary>
    /// CHG-235 (ruling 28 Nov): one record by (topic, purpose). A record on the backfill topic must carry purpose BACKFILL and
    /// goes to the store, which hands it to BackfillResponseWriter (Task 4.2B, unchanged); a live record on the live topic takes
    /// the live path as before. A misplaced record is dropped and counted by <paramref name="topics"/> (true: handled, its
    /// offset goes on). False when the store finds the record unparseable. CHG-293: a cascade pair record is never a
    /// recalculated one, so on the backfill topic it routes as a live record there (dropped, counted).
    /// </summary>
    internal static async Task<bool> ApplyAsync(ResponseResultStore store, BackfillTopicGuard topics, string topic, string json,
        CancellationToken ct)
    {
        var backfillRecord = BackfillTopicGuard.IsBackfillRecord(json);
        if (backfillRecord && string.Equals(topic, topics.BackfillTopic, StringComparison.Ordinal) && CascadePairRecord.IsPairRecord(json))
            backfillRecord = false;
        var route = topics.Classify(topic, backfillRecord);
        if (route is BackfillRoute.DropLiveOnBackfillTopic or BackfillRoute.DropBackfillOnLiveTopic) return true;
        return await store.ApplyAsync(json, ct);
    }
}
