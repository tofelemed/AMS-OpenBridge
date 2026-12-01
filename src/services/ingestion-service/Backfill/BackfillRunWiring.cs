using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Traverse.IngestionService.Backfill;

public static class BackfillRunWiring
{
    /// <summary>CHG-228 Task 1.5: DI for the preview, the run register, the runner and the API (one call from
    /// Program.cs). Needs AddBackfillPublisher, CplmRegistryClient, DataSourceRepository and CredentialCipher.</summary>
    public static IServiceCollection AddBackfillRuns(this IServiceCollection services)
    {
        services.AddSingleton(sp => BackfillOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<IBackfillRunStore, BackfillRunStore>();
        // Built at first use: a bad IotDb:LoopRootPrefix fails previews and runs, never the live ingestion host.
        services.AddSingleton<IHistorianPresence>(sp => new DeferredHistorianPresence(() =>
        {
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(HistorianPresence));
            http.Timeout = HistorianPresence.ClientTimeout;   // CHG-245 (F1): 30 s, not the 100 s default
            return HistorianPresence.FromConfig(sp.GetRequiredService<IConfiguration>(), http);
        }));
        services.AddSingleton<IBackfillRegistry, CplmBackfillRegistry>();
        services.AddSingleton(_ => new OtDeviceDirectory());   // Task 1.2b: OT device lookups, cached for an hour
        // Task 1.2e: which live source feeds each loop (ingestion.loop_state), for its grid.
        services.TryAddSingleton<Gaps.ILoopFeedState, Gaps.LoopStateSourceLoops>();
        services.AddSingleton<IBackfillSourceFactory, BackfillSourceFactory>();
        services.AddSingleton<IBackfillRunClock, SystemBackfillRunClock>();
        services.TryAddSingleton<IRollupRebuilder, NoOpRollupRebuilder>();   // Task 1.5b registers the real one
        services.AddSingleton(sp => new BackfillPreviewer(sp.GetRequiredService<IHistorianPresence>(),
            sp.GetRequiredService<BackfillOptions>()));   // CHG-245: the preview's time limits
        services.AddSingleton<BackfillApi>();
        services.AddSingleton(sp => new BackfillRunner(
            sp.GetRequiredService<IBackfillRunStore>(), sp.GetRequiredService<IBackfillSourceFactory>(),
            sp.GetRequiredService<IBackfillRegistry>(), sp.GetRequiredService<IHistorianPresence>(),
            sp.GetRequiredService<BackfillPreviewer>(),
            // Resolved per run, not at host start: with Kafka:BootstrapServers blank the sink throws on construction.
            () => sp.GetRequiredService<IBackfillPublisher>(),
            sp.GetRequiredService<IRollupRebuilder>(), sp.GetRequiredService<IBackfillRunClock>(),
            sp.GetRequiredService<BackfillOptions>(), sp.GetRequiredService<ILogger<BackfillRunner>>()));
        services.AddHostedService(sp => sp.GetRequiredService<BackfillRunner>());
        return services;
    }
}

/// <summary>Builds the real <see cref="HistorianPresence"/> on first call (a configuration error is then reported on
/// every call, as Lazy caches it).</summary>
internal sealed class DeferredHistorianPresence : IHistorianPresence
{
    private readonly Lazy<HistorianPresence> _inner;
    public DeferredHistorianPresence(Func<HistorianPresence> build) => _inner = new Lazy<HistorianPresence>(build);

    public Task<IReadOnlyDictionary<long, int>> CountPerHourAsync(string loopId, long fromMs, long toMs, CancellationToken ct) =>
        _inner.Value.CountPerHourAsync(loopId, fromMs, toMs, ct);

    public Task<IReadOnlySet<long>> TimestampsAsync(string loopId, long fromMs, long toMs, CancellationToken ct) =>
        _inner.Value.TimestampsAsync(loopId, fromMs, toMs, ct);

    public Task<IReadOnlyDictionary<long, int>> SlotCountsAsync(string loopId, long fromMs, long toMs, int gridSeconds,
        CancellationToken ct) => _inner.Value.SlotCountsAsync(loopId, fromMs, toMs, gridSeconds, ct);

    /// <summary>Still built at first use, so a configuration error stays a preview error, never a start-up one.</summary>
    public IHistorianPresence WithStatementTimeout(TimeSpan timeout) =>
        new DeferredHistorianPresence(() => _inner.Value.WithStatementTimeout(timeout));

    public Task<IReadOnlyList<OtParameterPoint>> LastRowBeforeAsync(string loopId, long beforeMs, CancellationToken ct) =>
        _inner.Value.LastRowBeforeAsync(loopId, beforeMs, ct);
}
