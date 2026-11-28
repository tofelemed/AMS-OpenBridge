using System.Globalization;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>CHG-236 Task 5.1 settings (Gaps:* in configuration). Out-of-range values fall back to the defaults.</summary>
/// <param name="Enabled">Gaps:Enabled. False: no detector, the subscriber behaves as before (a production off switch).</param>
/// <param name="OpenAfterMinutes">A gap opens after this long without a new sample from an active loop; a closed gap
/// shorter than this is deleted (the 95 % rule already tolerates it).</param>
/// <param name="SourceWideShare">This share of a source's active loops opening gaps together makes one source-wide gap,
/// and the same share having data again closes it.</param>
/// <param name="SourceWideWindowMinutes">"Together": their gaps opened within this many minutes of each other.</param>
public sealed record GapOptions(
    bool Enabled = true, int OpenAfterMinutes = 10, double SourceWideShare = 0.9, int SourceWideWindowMinutes = 5)
{
    public static GapOptions From(IConfiguration c) => new(
        !string.Equals(c["Gaps:Enabled"], "false", StringComparison.OrdinalIgnoreCase),
        Int(c, "Gaps:OpenAfterMinutes", 10),
        double.TryParse(c["Gaps:SourceWideShare"], NumberStyles.Float, CultureInfo.InvariantCulture, out var share)
            && share is > 0 and <= 1 ? share : 0.9,
        Int(c, "Gaps:SourceWideWindowMinutes", 5));

    private static int Int(IConfiguration c, string key, int fallback) =>
        int.TryParse(c[key], out var v) && v > 0 ? v : fallback;
}

/// <summary>Makes one <see cref="GapDetector"/> per live data source (subscriber).</summary>
public sealed class GapDetectorFactory
{
    private readonly IDataGapStore _store;
    private readonly GapOptions _options;
    private readonly ILoggerFactory _loggers;
    private readonly Func<long> _clock;

    /// <param name="clock">Wall clock in Unix ms (tests pass a fake one).</param>
    public GapDetectorFactory(IDataGapStore store, GapOptions options, ILoggerFactory loggers, Func<long>? clock = null)
    {
        _store = store;
        _options = options;
        _loggers = loggers;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>Null when Gaps:Enabled is false.</summary>
    public GapDetector? Create(Guid dataSourceId, string sourceName, LoopRegistryCache registry) =>
        _options.Enabled
            ? new GapDetector(dataSourceId, sourceName, registry, _store, _options, _clock, _loggers.CreateLogger<GapDetector>())
            : null;
}

public static class GapWiring
{
    /// <summary>CHG-236 Task 5.1: DI for the gap register and the detector factory (one call from Program.cs). The
    /// OT ingestion host hands the factory to every loop subscriber. Needs NpgsqlDataSource.</summary>
    public static IServiceCollection AddDataGaps(this IServiceCollection services)
    {
        services.AddSingleton(sp => GapOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<IDataGapStore, DataGapStore>();
        services.AddSingleton(sp => new GapDetectorFactory(sp.GetRequiredService<IDataGapStore>(),
            sp.GetRequiredService<GapOptions>(), sp.GetRequiredService<ILoggerFactory>()));
        return services;
    }
}
