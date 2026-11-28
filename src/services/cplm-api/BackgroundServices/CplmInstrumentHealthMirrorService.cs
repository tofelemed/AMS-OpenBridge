// v2.5 Task 1H.5: consumes the Instrumental health observations (traverse.cpa.instrument.health.v1)
// and the Flink health contexts (traverse.cpa.context.instrument-health.v1) into the cpm.* mirror
// through InstrumentHealthMirrorWriter. Own consumer group (single member, static membership),
// offsets stored only after the row is written, so a DB outage replays instead of skipping.
// CHG-238: it did not - the loop read on past a failed record, and the next stored offset passed it. Each record now runs
// through ConsumerDbRetry: a transient database error seeks back and retries (every write is an idempotent upsert); an
// unparseable record or a permanent error is skipped and counted.
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.Services;

namespace Traverse.CplmApi.BackgroundServices;

public sealed class CplmInstrumentHealthMirrorService : BackgroundService
{
    public const string ConsumerName = "health";
    private readonly ILogger<CplmInstrumentHealthMirrorService> _logger;
    private readonly CplmOptions _options;
    private readonly IConsumer<string, string> _consumer;
    private readonly ConsumerHeartbeat _heartbeat;
    private readonly SingleMemberGuard _guard;
    private readonly InstrumentHealthMirrorWriter _writer;
    private readonly ConsumerDbRetry _retry;

    public CplmInstrumentHealthMirrorService(
        ILogger<CplmInstrumentHealthMirrorService> logger,
        IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions> kafkaOptions,
        IOptions<CplmOptions> cplmOptions,
        ConsumerHeartbeat heartbeat,
        SingleMemberGuard guard,
        InstrumentHealthMirrorWriter writer,
        ConsumerRetryStats? retryStats = null)   // CHG-238: /health database state
    {
        _logger = logger;
        _options = cplmOptions.Value;
        _heartbeat = heartbeat;
        _guard = guard;
        _writer = writer;
        var group = _options.ConsumerGroupId.Replace("-results", "") + "-health";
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
        var topics = new[] { _options.InstrumentHealthTopic, _options.InstrumentHealthContextTopic };
        _consumer.Subscribe(topics);
        _logger.LogInformation("CplmInstrumentHealthMirrorService subscribed to {Topics}", string.Join(", ", topics));
        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat.Report(ConsumerName, _retry.Phase);   // CHG-238: CONSUMING or WAITING_FOR_DATABASE
            try
            {
                var result = _consumer.Consume(TimeSpan.FromMilliseconds(500));
                if (result is null) continue;
                await HandleAsync(result, stoppingToken);
            }
            catch (ConsumeException ex) { _logger.LogError(ex, "Kafka consume error in CplmInstrumentHealthMirrorService"); }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in the instrument health consume loop");
                try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
        _consumer.Close();
    }

    /// <summary>CHG-238: one consumed record through the shared retry (the loop's step; tests call it). An unparseable record
    /// (the writer returns false) is skipped and counted with its offset.</summary>
    internal async Task<RecordOutcome> HandleAsync(ConsumeResult<string, string> result, CancellationToken ct)
    {
        var json = result.Message.Value;
        var outcome = await _retry.ProcessAsync(result, c => string.IsNullOrWhiteSpace(json) ? Task.FromResult(true)
            : result.Topic == _options.InstrumentHealthContextTopic ? _writer.ApplyContextAsync(json, c) : _writer.ApplyObservationAsync(json, c), ct);
        if (outcome == RecordOutcome.Stored)
            _heartbeat.ReportLag(ConsumerName, (long)(DateTimeOffset.UtcNow - result.Message.Timestamp.UtcDateTime).TotalMilliseconds);
        return outcome;
    }
}
