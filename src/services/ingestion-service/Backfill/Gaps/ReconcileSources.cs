using Microsoft.Extensions.DependencyInjection.Extensions;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>CHG-236 Task 5.3: a live loop source the daily check covers, with its grid.</summary>
public sealed record ReconcileSource(Guid SourceId, int GridSeconds);

/// <summary>The active live loop sources (MQTT_LOOP_SAMPLES); their ids are the gaps' data_source_id.</summary>
public interface IReconcileSources
{
    Task<IReadOnlyList<ReconcileSource>> ActiveAsync(CancellationToken ct);
}

public sealed class RepositoryReconcileSources : IReconcileSources
{
    private readonly DataSourceRepository _repo;

    public RepositoryReconcileSources(DataSourceRepository repo) => _repo = repo;

    public async Task<IReadOnlyList<ReconcileSource>> ActiveAsync(CancellationToken ct) =>
        (await _repo.ListAsync(activeOnly: true))
        .Where(r => r.IsActive && r.ProfileType == LoopSourceConflicts.LoopProfile)
        .Select(r => new ReconcileSource(r.ConfigId,
            (ProfileConfig.FromJson(r.ProfileConfig).LoopIngest ?? new LoopIngestConfig()).Resolve().GridSeconds))
        .ToList();
}

/// <summary>Gaps:ReconcileAtUtc ("HH:mm", default 01:00) and Gaps:ReconcileDays (default 3). Bad values fall back.</summary>
public sealed record ReconcileOptions(TimeSpan AtUtc, int Days)
{
    public static ReconcileOptions From(IConfiguration c) => new(
        TimeSpan.TryParse(c["Gaps:ReconcileAtUtc"], System.Globalization.CultureInfo.InvariantCulture, out var at)
            && at >= TimeSpan.Zero && at < TimeSpan.FromDays(1) ? at : TimeSpan.FromHours(1),
        int.TryParse(c["Gaps:ReconcileDays"], out var days) && days > 0 ? days : 3);
}

public static class ReconcileWiring
{
    /// <summary>CHG-236 Task 5.3: the daily historian check (called by AddDataGapAutomation).</summary>
    public static IServiceCollection AddHistorianReconciler(this IServiceCollection services)
    {
        services.AddSingleton(sp => ReconcileOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.TryAddSingleton<IReconcileSources, RepositoryReconcileSources>();
        services.AddSingleton<HistorianReconciler>();
        services.AddHostedService(sp => sp.GetRequiredService<HistorianReconciler>());
        return services;
    }
}
