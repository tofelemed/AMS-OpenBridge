// v2.5 Task 2B.2: consumes G12 results (traverse.cpa.clpm.response.results.v1) into the
// response tables through ResponseResultStore. Own consumer group (single member, static
// membership); offsets stored only after the rows are written, so a DB outage replays instead
// of skipping. Verbatim persistence: nothing is recomputed here.
// CHG-235 (data-gap backfill, ruling 28 Nov): the same group also reads traverse.cpa.clpm.response.results.backfill.v1, the
// recalculation's own topic (recalculated events never travel on the live one); misplaced records are dropped and counted.
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;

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

    public CplmResponseConsumerService(
        ILogger<CplmResponseConsumerService> logger,
        IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions> kafkaOptions,
        IOptions<CplmOptions> cplmOptions,
        ConsumerHeartbeat heartbeat,
        SingleMemberGuard guard,
        ResponseResultStore store,
        Traverse.CplmApi.Services.Backfill.BackfillTopicDrops? drops = null)   // CHG-235 (final review, minor 8)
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
        .SetPartitionsAssignedHandler((_, parts) => _guard.VerifySoleMembership(ConsumerName, parts))
        .Build();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        // CHG-235 (ruling 28 Nov): the live topic and the recalculation's own topic, in this one single-member group
        _consumer.Subscribe(_topics.Topics);
        _logger.LogInformation("CplmResponseConsumerService subscribed to {Topics}", string.Join(", ", _topics.Topics));
        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat.Report(ConsumerName, "CONSUMING");
            try
            {
                var result = _consumer.Consume(TimeSpan.FromMilliseconds(500));
                if (result is null) continue;
                if (!string.IsNullOrWhiteSpace(result.Message.Value))
                {
                    var ok = await ApplyAsync(_store, _topics, result.Topic, result.Message.Value, stoppingToken);
                    if (!ok) _logger.LogWarning("Unparseable response record at offset {Offset} skipped", result.Offset);
                }
                _consumer.StoreOffset(result);
                _heartbeat.ReportLag(ConsumerName, (long)(DateTimeOffset.UtcNow - result.Message.Timestamp.UtcDateTime).TotalMilliseconds);
            }
            catch (ConsumeException ex) { _logger.LogError(ex, "Kafka consume error in CplmResponseConsumerService"); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error persisting response result; offset not stored");
                try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
        _consumer.Close();
    }

    /// <summary>
    /// CHG-235 (ruling 28 Nov): one record by (topic, purpose). A record on the backfill topic must carry purpose BACKFILL and
    /// goes to the store, which hands it to BackfillResponseWriter (Task 4.2B, unchanged); a live record on the live topic takes
    /// the live path as before. A misplaced record is dropped and counted by <paramref name="topics"/> (true: handled, its
    /// offset goes on). False when the store finds the record unparseable.
    /// </summary>
    internal static async Task<bool> ApplyAsync(ResponseResultStore store, BackfillTopicGuard topics, string topic, string json,
        CancellationToken ct)
    {
        var route = topics.Classify(topic, BackfillTopicGuard.IsBackfillRecord(json));
        if (route is BackfillRoute.DropLiveOnBackfillTopic or BackfillRoute.DropBackfillOnLiveTopic) return true;
        return await store.ApplyAsync(json, ct);
    }
}
