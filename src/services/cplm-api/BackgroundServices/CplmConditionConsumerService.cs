using Confluent.Kafka;
using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;

namespace Traverse.CplmApi.BackgroundServices;

/// <summary>
/// v2.5 Task 1D.5 (spec v6 R11) — persists the fast-path G10/G11 condition events
/// (traverse.cpa.clpm.condition.v1) verbatim into analytics.condition_event, so a valve
/// pinned at its limit or a frozen sensor is visible to the API within the dwell time,
/// not at the next 12 h fusion. Own consumer group (single member, STR-06), at-least-once
/// with an idempotent upsert that never regresses a CLOSED condition.
/// CHG-235 (data-gap backfill, Task 4.3 Part B): the same group also reads traverse.cpa.clpm.condition.backfill.v1 (ruling
/// 28 Nov: recalculated conditions never travel on the live topic). Its records (purpose BACKFILL, conditions the bounded
/// recalculation found over a gap) go to BackfillConditionWriter: stored once from the CLOSED record, replacing the live
/// condition the gap closed (SOURCE_GAP) and live's restart after the gap. Misplaced records are dropped and counted
/// (BackfillTopicGuard).
/// CHG-238: every record runs through ConsumerDbRetry - a transient database error seeks back and retries it until stored
/// (the live upsert is one idempotent statement, the recalculated write one transaction); a permanent one is skipped and counted.
/// </summary>
public sealed class CplmConditionConsumerService : BackgroundService
{
    private const string Name = "conditions";
    private readonly ILogger<CplmConditionConsumerService> _logger;
    private readonly NpgsqlDataSource _dataSource;
    private readonly CplmOptions _options;
    private readonly IConsumer<string, string> _consumer;
    private readonly ConsumerHeartbeat _heartbeat;
    private readonly SingleMemberGuard _guard;
    private readonly BackfillConditionWriter _backfill;
    private readonly BackfillTopicGuard _topics;
    private readonly ConsumerDbRetry _retry;
    private static int _schemaEnsured;

    public CplmConditionConsumerService(
        ILogger<CplmConditionConsumerService> logger,
        IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions> kafkaOptions,
        IOptions<CplmOptions> cplmOptions,
        ConsumerHeartbeat heartbeat,
        SingleMemberGuard guard,
        [FromKeyedServices("cplm")] NpgsqlDataSource dataSource,
        BackfillTopicDrops? drops = null,             // CHG-235 (final review, minor 8): the guard's drop counters in /health
        ConsumerRetryStats? retryStats = null)        // CHG-238: /health database state
    {
        _logger = logger;
        _dataSource = dataSource;
        _options = cplmOptions.Value;
        _heartbeat = heartbeat;
        _guard = guard;
        _backfill = new BackfillConditionWriter(logger);
        _topics = new BackfillTopicGuard(Name, _options.ConditionTopic, _options.ConditionBackfillTopic, logger, drops);
        _consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = kafkaOptions.Value.BootstrapServers,
            GroupId = _options.ConsumerGroupId + "-" + Name,
            GroupInstanceId = _options.ConsumerGroupId + "-" + Name + "-sole",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = true,
            EnableAutoOffsetStore = false
        })
        // CHG-238 (review M-1): the sole-member check plus the retry's waiting partitions on assign / revoke / lost
            .WithRetryRebalance(parts => _guard.VerifySoleMembership(Name, parts), () => _retry)
        .Build();
        // CHG-238: a transient database error seeks back and retries the record (live and recalculated alike)
        _retry = new ConsumerDbRetry(Name, new KafkaRecordCursor(_consumer), logger, heartbeat, retryStats);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat.Report(Name, "ENSURING_SCHEMA");
            try { await EnsureSchemaAsync(stoppingToken); break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Condition-event schema not ensured yet; retrying in 10s");
                try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
        if (stoppingToken.IsCancellationRequested) return;

        // CHG-235 (ruling 28 Nov): the live topic and the recalculation's own topic, in this one single-member group
        _consumer.Subscribe(_topics.Topics);
        _logger.LogInformation("CplmConditionConsumerService subscribed to {Topics}", string.Join(", ", _topics.Topics));

        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat.Report(Name, _retry.Phase);   // CHG-238: CONSUMING or WAITING_FOR_DATABASE
            try
            {
                var result = _consumer.Consume(TimeSpan.FromMilliseconds(500));
                if (result is null) continue;
                await HandleAsync(result, stoppingToken);
            }
            catch (ConsumeException ex) { _logger.LogError(ex, "Kafka consume error in CplmConditionConsumerService"); }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in the condition-event consume loop");
                try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
        _consumer.Close();
    }

    /// <summary>CHG-238: one consumed record through the shared retry (the loop's step; tests call it).</summary>
    internal Task<RecordOutcome> HandleAsync(ConsumeResult<string, string> result, CancellationToken ct) =>
        _retry.ProcessAsync(result, c => string.IsNullOrWhiteSpace(result.Message.Value)
            ? Task.FromResult(true)
            : ApplyAsync(_dataSource, _backfill, _topics, _logger, result.Topic, result.Message.Value, c), ct);

    /// <summary>One record: a live condition is upserted as before; CHG-235 a BACKFILL condition (the recalculation's
    /// detector replay over a gap, on the backfill topic) goes to <see cref="BackfillConditionWriter"/>. A misplaced record
    /// (BACKFILL on the live topic, or not BACKFILL on the backfill topic) is dropped and counted by <paramref name="topics"/>.
    /// CHG-238: false when the record is not a condition (skipped and counted by the retry); a database error is thrown.</summary>
    internal static async Task<bool> ApplyAsync(NpgsqlDataSource dataSource, BackfillConditionWriter backfill, BackfillTopicGuard topics,
        ILogger logger, string topic, string json, CancellationToken ct)
    {
        var route = topics.Classify(topic, BackfillTopicGuard.IsBackfillRecord(json));
        if (route is BackfillRoute.DropLiveOnBackfillTopic or BackfillRoute.DropBackfillOnLiveTopic) return true;
        var row = RecordRejectedException.Parse(() => ConditionEventStore.Parse(json));   // N-1: parse step, no database call yet
        if (row is null)
        {
            // Not a condition record (or unusable): skip and advance — a poison pill must
            // not block the partition. Logged so a producer change is not silent.
            logger.LogWarning("Skipping unparseable condition record: {Snippet}", json.Length <= 160 ? json : json[..160] + "…");
            return false;
        }
        if (route == BackfillRoute.Backfill)
        {
            await backfill.PersistAsync(dataSource, json, row, ct);
            return true;
        }
        // fix round 1 (ruling): one statement - skip the live write when a recalculated condition covers its span (the backfill
        // topic has no order against this one), otherwise the upsert exactly as before
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var (superseded, _) = await conn.QuerySingleAsync<(bool Superseded, long Written)>(ConditionEventStore.LiveUpsertSql, row);
        if (superseded) backfill.NoteLiveSuperseded(row);
        return true;
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _schemaEnsured, 1, 0) != 0) return;
        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync(ct);
            await conn.ExecuteAsync(ConditionEventStore.EnsureSchemaSql);
            _logger.LogInformation("CPLM condition-event schema ensured");
        }
        catch { Interlocked.Exchange(ref _schemaEnsured, 0); throw; }
    }
}
