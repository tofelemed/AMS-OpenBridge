using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.7 settings (LateRouting:* in configuration).</summary>
/// <param name="QuietMinutes">Minutes without a late message before the late-run goes VERIFYING -> LOADED.</param>
/// <param name="MaxBufferedPerLoop">Late samples waiting per loop; beyond it the oldest go to the DLQ. Default 20,000
/// (controller ruling: about 290 MB for 161 loops; Phase 5 gap detection and OT backfill cover the overflow).</param>
/// <param name="FlushSeconds">How often the waiting samples are joined and published.</param>
/// <param name="MaxSamplesPerSecond">The router's own publishing rate, separate from the runner's
/// Backfill:MaxSamplesPerSecond, so router plus runner stays bounded.</param>
/// <param name="MaxOpenMinutes">A late-run closes after this long even if late messages keep arriving.</param>
public sealed record LateRoutingOptions(
    int QuietMinutes = 10, int MaxBufferedPerLoop = 20_000, int FlushSeconds = 60, int MaxSamplesPerSecond = 1000,
    int MaxOpenMinutes = 60)
{
    public static LateRoutingOptions From(IConfiguration c) => new(
        Int(c, "LateRouting:QuietMinutes", 10), Int(c, "LateRouting:MaxBufferedPerLoop", 20_000),
        Int(c, "LateRouting:FlushSeconds", 60), Int(c, "LateRouting:MaxSamplesPerSecond", 1000),
        Int(c, "LateRouting:MaxOpenMinutes", 60));

    private static int Int(IConfiguration c, string key, int fallback) =>
        int.TryParse(c[key], out var v) && v > 0 ? v : fallback;
}

public static class LateRoutingWiring
{
    /// <summary>CHG-228 Task 1.7: DI for the late-sample router (one call from Program.cs). It is the hosted service and
    /// the live door's <see cref="ILateSampleRouter"/>. Needs AddBackfillPublisher, AddBackfillRuns (after
    /// AddBackfillRollupAndRunEvents for the real rollup) and ILoopSampleSink.</summary>
    public static IServiceCollection AddLateSampleRouting(this IServiceCollection services)
    {
        services.AddSingleton(sp => LateRoutingOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var store = sp.GetRequiredService<IBackfillRunStore>();
            var ours = sp.GetRequiredService<IHistorianPresence>();
            var clock = sp.GetRequiredService<IBackfillRunClock>();
            var options = sp.GetRequiredService<BackfillOptions>();
            var log = sp.GetRequiredService<ILogger<LateSampleRouter>>();
            var late = sp.GetRequiredService<LateRoutingOptions>();
            return new LateSampleRouter(store, ours,
                new BackfillVerifier(store, ours, sp.GetRequiredService<IRollupRebuilder>(), clock, options, log),
                // Its OWN publisher (not the runner's singleton) with its own rate, on the shared Kafka sink, built at
                // first use: an unset Kafka fails the flush, never the host.
                () => new BackfillSampleProducer(config, sp.GetRequiredService<IBackfillKafkaSink>(),
                    sp.GetRequiredService<IBackfillClock>(), late.MaxSamplesPerSecond),
                sp.GetRequiredService<ILoopSampleSink>(), clock, late, options, log);
        });
        services.AddSingleton<ILateSampleRouter>(sp => sp.GetRequiredService<LateSampleRouter>());
        services.AddHostedService(sp => sp.GetRequiredService<LateSampleRouter>());
        return services;
    }
}
