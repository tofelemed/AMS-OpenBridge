using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.OnDemand;

namespace Traverse.CplmApi.BackgroundServices;

/// <summary>
/// CHG-102 Phase 5c — consumes the on-demand job's status topic (traverse.cpa.clpm.evaluation.status.v1) and moves the
/// EVALUATE analysis runs on: RUNNING, SUCCEEDED (stored FINISHED) or FAILED, the job's figures merged into the run's
/// manifest. Applying is idempotent and order-safe (EvaluationRunStore.ApplyStatusAsync), so a redelivery or a late
/// RUNNING changes nothing. Consumers instance only, own group (Cplm:OnDemand:ConsumerGroupId), one member. A minute
/// timer also fails runs nobody answered (Cplm:OnDemand:TimeoutMinutes).
/// CHG-238: each record runs through ConsumerDbRetry - a transient database error seeks back and retries it (a status lost to
/// an outage left the run to the timeout); an unreadable record or a permanent error is skipped and counted.
/// </summary>
public sealed class EvaluationStatusConsumerService : BackgroundService
{
    private const string Name = "evaluation-status";
    private readonly ILogger<EvaluationStatusConsumerService> _logger;
    private readonly EvaluationRunStore _runs;
    private readonly EvaluationOptions _options;
    private readonly ConsumerHeartbeat _heartbeat;
    private readonly SingleMemberGuard _guard;
    private readonly string _brokers;
    private readonly ConsumerRetryStats? _retryStats;
    /// <summary>CHG-238: built over the Kafka consumer when ExecuteAsync creates it (<see cref="Retry"/>).</summary>
    private ConsumerDbRetry? _retry;

    public EvaluationStatusConsumerService(ILogger<EvaluationStatusConsumerService> logger,
        IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions> kafka, IOptions<EvaluationOptions> options,
        ConsumerHeartbeat heartbeat, SingleMemberGuard guard, [FromKeyedServices("cplm")] NpgsqlDataSource db,
        ConsumerRetryStats? retryStats = null)   // CHG-238: /health database state
    {
        _logger = logger;
        _options = options.Value;
        _heartbeat = heartbeat;
        _guard = guard;
        _brokers = kafka.Value.BootstrapServers;
        _runs = new EvaluationRunStore(db);
        _retryStats = retryStats;
    }

    /// <summary>CHG-238: the shared retry over this consumer's cursor - the Kafka consumer ExecuteAsync builds (tests: a fake).</summary>
    internal ConsumerDbRetry Retry(IRecordCursor cursor) => _retry = new ConsumerDbRetry(Name, cursor, _logger, _heartbeat, _retryStats);

    /// <summary>CHG-238: one consumed record through the shared retry (the loop's step; tests call it). Unreadable: skipped and
    /// counted; a status that may not follow the stored one is handled (nothing to write).</summary>
    internal Task<RecordOutcome> HandleAsync(ConsumeResult<string, string> result, CancellationToken ct) =>
        (_retry ?? throw new InvalidOperationException("no cursor yet")).ProcessAsync(result, async c =>
        {
            var json = result.Message.Value;
            return string.IsNullOrWhiteSpace(json) || await ApplyAsync(json, c) || EvaluationStatus.Parse(json) is not null;
        }, ct);

    /// <summary>One record (tests call it). False = skipped (not ours, or a state that may not follow the stored one).</summary>
    public async Task<bool> ApplyAsync(string json, CancellationToken ct)
    {
        var status = EvaluationStatus.Parse(json);
        if (status is null)
        {
            _logger.LogWarning("Skipping an unreadable evaluation status record: {Snippet}", json.Length <= 160 ? json : json[..160] + "…");
            return false;
        }
        var applied = await _runs.ApplyStatusAsync(status, ct);
        if (applied && status.State is "SUCCEEDED" or "FAILED")
            _logger.LogInformation("Evaluation {Run} {State} ({Samples} samples, {Artifacts} artifacts, {Elapsed} ms){Error}",
                status.AnalysisRunId, status.State, status.Samples, status.Artifacts, status.ElapsedMs,
                status.Error is null ? "" : ": " + status.Error);
        return applied;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (!_options.Enabled) { _logger.LogInformation("On-demand evaluation disabled by Cplm:OnDemand:Enabled"); return; }
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = _brokers,
            GroupId = _options.ConsumerGroupId,
            GroupInstanceId = _options.ConsumerGroupId + "-sole",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = true,
            EnableAutoOffsetStore = false,
            // the status topic may not exist yet on a cluster the job has never started on
            AllowAutoCreateTopics = false,
        })
        // CHG-238 (review M-1): the sole-member check plus the retry's waiting partitions on assign / revoke / lost
            .WithRetryRebalance(parts => _guard.VerifySoleMembership(Name, parts), () => _retry).Build();
        consumer.Subscribe(_options.StatusTopic);
        _logger.LogInformation("EvaluationStatusConsumerService subscribed to {Topic} (group {Group})", _options.StatusTopic, _options.ConsumerGroupId);
        var retry = Retry(new KafkaRecordCursor(consumer));
        var lastSweep = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat.Report(Name, retry.Phase);   // CHG-238: CONSUMING or WAITING_FOR_DATABASE
            try
            {
                var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
                if (result is not null) await HandleAsync(result, stoppingToken);
                if (DateTimeOffset.UtcNow - lastSweep > TimeSpan.FromMinutes(1))
                {
                    lastSweep = DateTimeOffset.UtcNow;
                    try
                    {
                        var expired = await _runs.ExpireStaleAsync(_options.TimeoutMinutes, null, stoppingToken);
                        if (expired > 0)
                            _logger.LogWarning("{Count} evaluation run(s) had no answer from the on-demand job within {Minutes} min - FAILED {Code}",
                                expired, _options.TimeoutMinutes, EvaluationStates.NoResponse);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Unanswered evaluation runs not checked (next try in 1 min)");
                    }
                }
            }
            catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
            {
                // not created yet (no job has run): wait for it instead of logging a stack per poll
                try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (OperationCanceledException) { break; }
            }
            catch (ConsumeException ex) { _logger.LogError(ex, "Kafka consume error in EvaluationStatusConsumerService"); }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in the evaluation status consume loop");
                try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
        consumer.Close();
    }
}
