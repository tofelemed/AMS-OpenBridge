using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;

namespace Traverse.CplmApi.BackgroundServices;

/// <summary>What one run event did (tests read it).</summary>
public enum BackfillRunEventOutcome { Ignored, AlreadyStarted, DoneWithoutJob, Started, Failed, Queued }

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.4) - consumes traverse.cpa.backfill.runs.v1 (group traverse-cpa-cplm-backfill-runs, ONE
/// member: the consumers instance, static membership, the split guard) and reacts only to LOADED from ingestion: it plans the
/// recalculation, publishes RECALCULATING (origin cplm-api) and submits the first segment. BackfillRecalcMonitor follows the
/// job and publishes DONE or FAILED. A range older than 13 days, or one with nothing missing or incomplete, ends DONE at once.
/// A redelivered LOADED event whose backfill already has a run does nothing. An infrastructure error (database, Kafka) leaves
/// the event unstored and reads it again (seek back); only a submission Flink refused ends the run FAILED.
/// Final-review B-I1: one recalculation at a time across backfills - while another backfill is open (its job running or
/// draining, or itself queued) the event is answered with RECALCULATING and a queue marker instead of a submission
/// (BackfillRecalcQueue); the monitor starts it later, oldest LOADED first.
/// </summary>
public sealed class BackfillRunEventConsumer : BackgroundService
{
    private const string Name = "backfill-runs";
    private readonly ILogger<BackfillRunEventConsumer> _logger;
    private readonly BackfillRecalcOptions _options;
    private readonly ConsumerHeartbeat _heartbeat;
    private readonly SingleMemberGuard _guard;
    private readonly IBackfillRecalcStore _store;
    private readonly BackfillRecalcStarter _starter;
    private readonly string _brokers;

    public BackfillRunEventConsumer(ILogger<BackfillRunEventConsumer> logger, IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions> kafka,
        IOptions<BackfillRecalcOptions> options, ConsumerHeartbeat heartbeat, SingleMemberGuard guard, IBackfillRecalcStore store,
        BackfillRecalcStarter starter)
    {
        _logger = logger;
        _options = options.Value;
        _heartbeat = heartbeat;
        _guard = guard;
        _store = store;
        _starter = starter;
        _brokers = kafka.Value.BootstrapServers;
    }

    /// <summary>One run event (tests call it). Throws on an infrastructure error, so the event is read again.</summary>
    public async Task<BackfillRunEventOutcome> HandleAsync(string json, DateTimeOffset now, CancellationToken ct)
    {
        var evt = BackfillRunEvent.Parse(json);
        if (evt is null)
        {
            _logger.LogWarning("Skipping an unreadable backfill run event: {Snippet}", json.Length <= 160 ? json : json[..160] + "…");
            return BackfillRunEventOutcome.Ignored;
        }
        if (evt.Origin != BackfillRunEvent.IngestionOrigin || evt.State != BackfillRunEvent.Loaded) return BackfillRunEventOutcome.Ignored;
        if ((await _store.RunsAsync(evt.BackfillId, ct)).Count > 0)
        {
            _logger.LogInformation("Backfill {Backfill}: LOADED read again; its recalculation already started", evt.BackfillId);
            return BackfillRunEventOutcome.AlreadyStarted;
        }

        var info = BackfillRunInfo.From(evt, now);
        var plan = await _starter.PlanAsync(info, ct);
        var (noWork, reason) = BackfillRecalcQueue.NoWork(plan);
        if (noWork)
        {
            await _starter.PublishAsync(info, BackfillRunEvent.Done, now, ct, 0, 0, reason);
            _logger.LogInformation("Backfill {Backfill}: nothing to recalculate ({Reason}); DONE", evt.BackfillId, reason ?? "no missing or incomplete result");
            return BackfillRunEventOutcome.DoneWithoutJob;
        }

        await _starter.PublishAsync(info, BackfillRunEvent.Recalculating, now, ct);
        if (BackfillRecalcQueue.Busy(await _store.OpenRunsAsync(ct), evt.BackfillId))
        {
            await _store.QueueAsync(plan, ct);
            _logger.LogInformation("Backfill {Backfill}: another backfill's recalculation is running or waiting; queued (started when the cluster is free, oldest first)",
                evt.BackfillId);
            return BackfillRunEventOutcome.Queued;
        }
        try
        {
            await _starter.SubmitNextAsync(plan, new HashSet<(int Segment, int Chunk)>(), ct);
            return BackfillRunEventOutcome.Started;
        }
        catch (InvalidOperationException ex)
        {
            // Flink refused or timed out (the core path marked the run SUBMIT_FAILED): report it once, then stop following.
            // The panel gets plain text; the detail is in the log and the run's error column.
            _logger.LogError(ex, "Backfill {Backfill}: the recalculation could not be started", evt.BackfillId);
            await _starter.PublishAsync(info, BackfillRunEvent.Failed, now, ct, error: BackfillRecalcMonitor.NotStarted);
            await _store.CloseAsync(evt.BackfillId, ct);
            return BackfillRunEventOutcome.Failed;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (!_options.Enabled) { _logger.LogInformation("Backfill recalculation disabled by Cplm:Backfill:Enabled"); return; }
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = _brokers,
            GroupId = _options.ConsumerGroupId,
            // STR-06: static membership names the intended sole member; the guard reports a second one (/health)
            GroupInstanceId = _options.ConsumerGroupId + "-sole",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = true,
            EnableAutoOffsetStore = false,
            AllowAutoCreateTopics = false,
            // one event can hold the poll loop through the jar upload and the submission (6-minute ceiling each)
            MaxPollIntervalMs = 15 * 60_000,
        }).SetPartitionsAssignedHandler((_, parts) => _guard.VerifySoleMembership(Name, parts)).Build();
        consumer.Subscribe(_options.RunsTopic);
        _logger.LogInformation("BackfillRunEventConsumer subscribed to {Topic} (group {Group})", _options.RunsTopic, _options.ConsumerGroupId);
        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat.Report(Name, "CONSUMING");
            ConsumeResult<string, string>? result = null;
            try
            {
                result = consumer.Consume(TimeSpan.FromMilliseconds(500));
                if (result is null) continue;
                if (!string.IsNullOrWhiteSpace(result.Message.Value)) await HandleAsync(result.Message.Value, DateTimeOffset.UtcNow, stoppingToken);
                consumer.StoreOffset(result);
            }
            catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
            {
                // the topic is created by the release's topic step; wait for it instead of logging a stack per poll
                try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (OperationCanceledException) { break; }
            }
            catch (ConsumeException ex) { _logger.LogError(ex, "Kafka consume error in BackfillRunEventConsumer"); }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // a stored offset would skip the event: go back to it and read it again after a pause
                _logger.LogError(ex, "Error handling a backfill run event; it is read again in 10 s");
                if (result is not null)
                    try { consumer.Seek(result.TopicPartitionOffset); } catch (KafkaException seek) { _logger.LogWarning(seek, "Seek back failed"); }
                try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
        consumer.Close();
    }
}
