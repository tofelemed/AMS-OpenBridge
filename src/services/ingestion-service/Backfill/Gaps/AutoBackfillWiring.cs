using Dapper;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>CHG-236 Task 5.2: the active OT IoTDB data sources (source_type IOTDB, profile IOTDB_LOOP_HISTORY).</summary>
public interface IOtSourceCatalog
{
    Task<IReadOnlyList<Guid>> ActiveOtSourcesAsync(CancellationToken ct);
}

public sealed class RepositoryOtSourceCatalog : IOtSourceCatalog
{
    private readonly DataSourceRepository _repo;

    public RepositoryOtSourceCatalog(DataSourceRepository repo) => _repo = repo;

    public async Task<IReadOnlyList<Guid>> ActiveOtSourcesAsync(CancellationToken ct) =>
        (await _repo.ListAsync(activeOnly: true))
        .Where(r => r.IsActive && r.SourceType == "IOTDB" && r.ProfileType == DataSourceValidation.IotDbProfile)
        .Select(r => r.ConfigId).ToList();
}

/// <summary>CHG-236 Task 5.2 review: the loops a live source delivers, from ingestion.loop_state (config_id = the live
/// source = a gap's data_source_id). Empty when the source has no rows yet.</summary>
public interface ISourceLoopCatalog
{
    Task<IReadOnlySet<string>> LoopIdsAsync(Guid liveSourceId, CancellationToken ct);
}

/// <summary>CHG-228 Task 1.2e fix round 1 (M1): loop id -> last_emitted_ts_ms of each ingestion.loop_state row of a live
/// source (case-insensitive ids). A row a source no longer feeds stays, but its time stops advancing, so the largest
/// time names the source that feeds the loop now (updated_at cannot: every snapshot re-saves every row).</summary>
public interface ILoopFeedState
{
    Task<IReadOnlyDictionary<string, long>> LastEmittedAsync(Guid liveSourceId, CancellationToken ct);
}

public sealed class LoopStateSourceLoops : ISourceLoopCatalog, ILoopFeedState
{
    private readonly NpgsqlDataSource _db;

    public LoopStateSourceLoops(NpgsqlDataSource db) => _db = db;

    public async Task<IReadOnlySet<string>> LoopIdsAsync(Guid liveSourceId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var ids = await conn.QueryAsync<string>(new CommandDefinition(
            "SELECT loop_id FROM ingestion.loop_state WHERE config_id = @liveSourceId", new { liveSourceId },
            cancellationToken: ct));
        return new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyDictionary<string, long>> LastEmittedAsync(Guid liveSourceId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<(string LoopId, long LastEmittedTsMs)>(new CommandDefinition(
            "SELECT loop_id, last_emitted_ts_ms FROM ingestion.loop_state WHERE config_id = @liveSourceId",
            new { liveSourceId }, cancellationToken: ct));
        var last = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (loopId, ts) in rows)   // ids differing only in case: keep the newer
            last[loopId] = Math.Max(ts, last.GetValueOrDefault(loopId, long.MinValue));
        return last;
    }
}

public static class AutoBackfillWiring
{
    /// <summary>CHG-236 Tasks 5.1 and 5.2 in one call from Program.cs: the gap register and detector
    /// (<see cref="GapWiring.AddDataGaps"/>), then the automatic backfill scheduler. Needs AddBackfillRuns (run register,
    /// OT source factory, registry, clock) and DataSourceRepository.</summary>
    public static IServiceCollection AddDataGapAutomation(this IServiceCollection services)
    {
        services.AddDataGaps();
        services.AddSingleton(sp => AutoBackfillOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.TryAddSingleton<IGapNotifier, LogGapNotifier>();
        services.AddSingleton<IOtSourceCatalog, RepositoryOtSourceCatalog>();
        services.AddSingleton<ISourceLoopCatalog, LoopStateSourceLoops>();
        services.TryAddSingleton<ILoopFeedState, LoopStateSourceLoops>();   // CHG-253: whole-source gap scope
        services.AddSingleton<GapApi>(); // Task 5.4: the gap list endpoints
        services.AddSingleton<AutoBackfillScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<AutoBackfillScheduler>());
        services.AddHistorianReconciler(); // Task 5.3: the daily historian check
        return services;
    }
}
