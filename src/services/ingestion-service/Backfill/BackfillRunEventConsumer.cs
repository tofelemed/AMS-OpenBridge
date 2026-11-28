using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 Task 1.5b: applies one run event published by cplm-api (origin "cplm-api") to ingestion's run register.
/// RECALCULATING, DONE (with results_updated / days_updated) and FAILED are the only ones that matter; our own
/// events, unknown backfill ids, ended runs and malformed text are ignored with a log line. Idempotent: Kafka
/// may redeliver and a new consumer group replays the topic.
/// </summary>
public sealed class BackfillRunEventHandler
{
    public const string CplmOrigin = "cplm-api";
    private const string DefaultError = "The recalculation failed in the analysis service";

    private readonly IBackfillRunStore _store;
    private readonly ILogger<BackfillRunEventHandler> _log;

    public BackfillRunEventHandler(IBackfillRunStore store, ILogger<BackfillRunEventHandler> log)
    {
        _store = store;
        _log = log;
    }

    public async Task HandleAsync(string json, CancellationToken ct)
    {
        var evt = BackfillRunEvent.TryParse(json);
        if (evt is null) { _log.LogWarning("Backfill run event skipped: not a run event"); return; }
        if (!string.Equals(evt.Origin, CplmOrigin, StringComparison.Ordinal)) return;   // our own events

        if (await _store.GetStateAsync(evt.BackfillId, ct) is null)
        {
            _log.LogInformation("Backfill run event for unknown backfill {BackfillId} ({State}) ignored", evt.BackfillId, evt.State);
            return;
        }

        var applied = evt.State switch
        {
            BackfillStates.Recalculating => await MoveAsync(evt.BackfillId, BackfillStates.Recalculating, null, ct),
            // VERIFYING, LOADED or RECALCULATING -> DONE (the same list as AcceptedFrom, in the store's SQL).
            BackfillStates.Done =>
                await _store.TryCompleteRecalculationAsync(evt.BackfillId, evt.ResultsUpdated, evt.DaysUpdated,
                    string.IsNullOrWhiteSpace(evt.Error) ? null : evt.Error, ct),
            BackfillStates.Failed => await MoveAsync(evt.BackfillId, BackfillStates.Failed,
                string.IsNullOrWhiteSpace(evt.Error) ? DefaultError : evt.Error, ct),
            _ => false,
        };
        _log.LogInformation("Backfill {BackfillId}: cplm-api event {State} {Outcome}", evt.BackfillId, evt.State,
            applied ? "applied" : "ignored (run is not waiting for it)");
    }

    /// <summary>
    /// Controller ruling (Task 1.5 fix round): the states a cplm-api event is accepted from. The runner announces
    /// LOADED before it sets LOADED, so an answer can find the run still VERIFYING. Terminal states (DONE, FAILED,
    /// CANCELLED) are never left, and a run never moves backwards (a replayed RECALCULATING after DONE changes nothing).
    /// QUEUED and LOADING are not listed: cplm-api answers only after the LOADED event.
    /// </summary>
    public static IReadOnlyList<string> AcceptedFrom(string eventState) => eventState switch
    {
        BackfillStates.Recalculating => new[] { BackfillStates.Verifying, BackfillStates.Loaded },
        BackfillStates.Done or BackfillStates.Failed =>
            new[] { BackfillStates.Verifying, BackfillStates.Loaded, BackfillStates.Recalculating },
        _ => Array.Empty<string>(),
    };

    /// <summary>One compare-and-set per accepted predecessor: at most one matches, and states only move forward.</summary>
    private async Task<bool> MoveAsync(Guid id, string to, string? error, CancellationToken ct)
    {
        foreach (var from in AcceptedFrom(to))
            if (await _store.TryTransitionAsync(id, from, to, error, ct)) return true;
        return false;
    }
}

/// <summary>
/// CHG-228 Task 1.5b: reads traverse.cpa.backfill.runs.v1 in the group traverse-ingestion-backfill-runs (ONE member
/// only: a second one would split the partitions). The offset is committed after the handler succeeded; a store
/// failure seeks back and retries, so no event is lost. Does nothing when Kafka:BootstrapServers is blank.
/// </summary>
public sealed class BackfillRunEventConsumer : BackgroundService
{
    public const string Topic = "traverse.cpa.backfill.runs.v1";
    public const string GroupId = "traverse-ingestion-backfill-runs";

    /// <summary>Final review M1: the same key the producer reads (Kafka:BackfillRunsTopic), so the two never split.</summary>
    public static string TopicFrom(IConfiguration config) =>
        string.IsNullOrWhiteSpace(config["Kafka:BackfillRunsTopic"]) ? Topic : config["Kafka:BackfillRunsTopic"]!.Trim();

    private readonly BackfillRunEventHandler _handler;
    private readonly IConfiguration _config;
    private readonly ILogger<BackfillRunEventConsumer> _log;

    public BackfillRunEventConsumer(BackfillRunEventHandler handler, IConfiguration config,
        ILogger<BackfillRunEventConsumer> log)
    {
        _handler = handler;
        _config = config;
        _log = log;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var bootstrap = _config["Kafka:BootstrapServers"];
        if (string.IsNullOrWhiteSpace(bootstrap))
        {
            _log.LogWarning("Kafka:BootstrapServers is not set; backfill run events from cplm-api are not consumed.");
            return Task.CompletedTask;
        }
        return Task.Run(() => RunWithRetryAsync(bootstrap, stoppingToken), stoppingToken);
    }

    /// <summary>Builds and subscribes the consumer; a throw there (bad config, client error) is logged and retried
    /// with a growing backoff, so it never stops the host (.NET 8 stops it on an unhandled throw).</summary>
    public async Task RunWithRetryAsync(string bootstrap, CancellationToken ct,
        Func<string, IConsumer<string, string>>? create = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        create ??= Create;
        delay ??= Task.Delay;
        var wait = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var consumer = create(bootstrap);
                consumer.Subscribe(TopicFrom(_config));
                await Loop(consumer, ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Backfill run event consumer could not run; retrying in {Seconds} s", wait.TotalSeconds);
                try { await delay(wait, ct); } catch (OperationCanceledException) { return; }
                wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 60));
            }
        }
    }

    private static IConsumer<string, string> Create(string bootstrap) =>
        new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrap,
            GroupId = GroupId,
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
        }).Build();

    private async Task Loop(IConsumer<string, string> consumer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ConsumeResult<string, string>? msg = null;
                try
                {
                    msg = consumer.Consume(ct);
                    if (msg?.Message?.Value is null) continue;
                    await _handler.HandleAsync(msg.Message.Value, ct);
                    consumer.Commit(msg);
                }
                catch (OperationCanceledException) { break; }
                catch (ConsumeException ex)
                {
                    _log.LogWarning(ex, "Backfill run event consume failed; retrying");
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Backfill run event handling failed; retrying the same event");
                    if (msg is not null) consumer.Seek(msg.TopicPartitionOffset);
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
        }
        catch (OperationCanceledException) { /* stopping */ }
        finally { consumer.Close(); }
    }
}

public static class BackfillRollupWiring
{
    /// <summary>CHG-228 Task 1.5b: the real rollup rebuilder (replaces the no-op of AddBackfillRuns, so call it after)
    /// and the consumer of cplm-api's run events. One call from Program.cs.</summary>
    public static IServiceCollection AddBackfillRollupAndRunEvents(this IServiceCollection services)
    {
        // Built at first use: a bad Backfill:KpiDb fails the run's rebuild, never the live ingestion host.
        services.Replace(ServiceDescriptor.Singleton<IRollupRebuilder>(sp => new SafeRollupRebuilder(
            new DeferredRollupRebuilder(() => RollupRebuilder.FromConfig(sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(RollupRebuilder)),
                sp.GetRequiredService<ILogger<RollupRebuilder>>())),
            sp.GetRequiredService<ILogger<SafeRollupRebuilder>>())));
        services.AddSingleton<BackfillRunEventHandler>();
        services.AddHostedService<BackfillRunEventConsumer>();
        return services;
    }
}

internal sealed class DeferredRollupRebuilder : IRollupRebuilder
{
    private readonly Lazy<RollupRebuilder> _inner;
    public DeferredRollupRebuilder(Func<RollupRebuilder> build) => _inner = new Lazy<RollupRebuilder>(build);

    public Task RebuildAsync(string loopId, long fromMs, long toMs, CancellationToken ct) =>
        _inner.Value.RebuildAsync(loopId, fromMs, toMs, ct);
}

/// <summary>
/// CHG-228: the 1-minute rollup is secondary to the raw data. A failed rebuild (bad config, IoTDB error) is logged
/// with the loop and range and counted (ingestion_backfill_rollup_failures_total), and never fails the run.
/// </summary>
public sealed class SafeRollupRebuilder : IRollupRebuilder
{
    private readonly IRollupRebuilder _inner;
    private readonly ILogger _log;
    private readonly Action _onFailure;

    public SafeRollupRebuilder(IRollupRebuilder inner, ILogger log, Action? onFailure = null)
    {
        _inner = inner;
        _log = log;
        _onFailure = onFailure ?? IngestionMetrics.BackfillRollupFailed;
    }

    public async Task RebuildAsync(string loopId, long fromMs, long toMs, CancellationToken ct)
    {
        try { await _inner.RebuildAsync(loopId, fromMs, toMs, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _onFailure();
            _log.LogError(ex, "1-minute rollup rebuild failed for loop {LoopId}, range {FromMs}..{ToMs}; the run continues",
                loopId, fromMs, toMs);
        }
    }
}
