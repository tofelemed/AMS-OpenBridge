using System.Text.Json;
using Dapper;
using Npgsql;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Health;

/// <summary>CHG-228 / CHG-236 Task 6.1e: reads the live in-process objects for /health.</summary>
public sealed class IngestionHealthLive : IHealthLive
{
    private readonly BackfillRunner _runner;
    private readonly LateSampleRouter _router;
    private readonly LateRoutingOptions _late;
    private readonly GapOptions _gaps;
    private readonly AutoBackfillOptions _auto;
    private readonly AutoBackfillScheduler _scheduler;
    private readonly HistorianReconciler _reconciler;
    private readonly GapDetectorFactory? _detectors;

    public IngestionHealthLive(BackfillRunner runner, LateSampleRouter router, LateRoutingOptions late, GapOptions gaps,
        AutoBackfillOptions auto, AutoBackfillScheduler scheduler, HistorianReconciler reconciler,
        GapDetectorFactory? detectors = null)
    {
        _detectors = detectors;
        _runner = runner;
        _router = router;
        _late = late;
        _gaps = gaps;
        _auto = auto;
        _scheduler = scheduler;
        _reconciler = reconciler;
    }

    public ActiveRunInfo? ActiveRun() => _runner.ActiveRun();

    public RetryCounters OtRetries()
    {
        var (retries, exhausted) = TransientReads.Snapshot();
        return new RetryCounters(retries, exhausted);
    }

    // The router has no off switch (LateRouting:* only tunes it), so it is enabled whenever the service runs.
    public LateRoutingLive Late()
    {
        var (open, openedAt, buffered) = _router.Status();
        return new LateRoutingLive(true, open, openedAt, buffered, _late.MaxBufferedPerLoop, IngestionMetrics.LateSampleCounts());
    }

    public GapsLive Gaps() => new(_gaps.Enabled, _auto.AutoEnabled, _scheduler.LastPassAt, _scheduler.LastError,
        _reconciler.LastRunAt, _reconciler.LastError is { } e ? "failed: " + e : _reconciler.LastResult,
        _detectors?.SourceWideStatuses());
}

/// <summary>The one cheap query behind /health: queued runs, the last finished run and the gap rows by state, in a
/// single round trip. ingestion.data_gap is small (one row per gap) and backfill_run is read through its state and
/// finished_at; the command carries its own timeout.</summary>
public sealed class IngestionHealthDb : IHealthDbReader
{
    private const string Sql = """
        SELECT
          (SELECT count(*) FROM ingestion.backfill_run WHERE state = 'QUEUED' AND trigger <> 'LATE_LIVE')::int AS queued,
          (SELECT row_to_json(r)::text FROM (
              SELECT backfill_id, state, error, finished_at FROM ingestion.backfill_run
              WHERE finished_at IS NOT NULL ORDER BY finished_at DESC LIMIT 1) r) AS last_run,
          (SELECT COALESCE(json_object_agg(state, n), '{}'::json)::text FROM (
              SELECT state, count(*) AS n FROM ingestion.data_gap GROUP BY state) g) AS gaps
        """;

    private sealed class Row
    {
        public int Queued { get; set; }
        public string? LastRun { get; set; }
        public string? Gaps { get; set; }
    }

    private readonly NpgsqlDataSource _db;

    public IngestionHealthDb(NpgsqlDataSource db) => _db = db;

    public async Task<HealthDbRead> ReadAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleAsync<Row>(new CommandDefinition(Sql, commandTimeout: 2, cancellationToken: ct));
        LastRunInfo? last = null;
        if (!string.IsNullOrEmpty(row.LastRun))
        {
            using var doc = JsonDocument.Parse(row.LastRun);
            var r = doc.RootElement;
            last = new LastRunInfo(r.GetProperty("backfill_id").GetGuid(), r.GetProperty("state").GetString() ?? "",
                r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null,
                r.TryGetProperty("finished_at", out var f) && f.ValueKind == JsonValueKind.String ? f.GetDateTimeOffset() : null);
        }
        var gaps = string.IsNullOrEmpty(row.Gaps)
            ? new Dictionary<string, int>()
            : JsonSerializer.Deserialize<Dictionary<string, int>>(row.Gaps) ?? new Dictionary<string, int>();
        return new HealthDbRead(row.Queued, last, gaps);
    }
}

public static class IngestionHealthWiring
{
    /// <summary>CHG-228 / CHG-236 Task 6.1e (one call from Program.cs, after the backfill, late-routing and gap wiring).</summary>
    public static IServiceCollection AddIngestionHealthReport(this IServiceCollection services)
    {
        services.AddSingleton<IHealthLive>(sp => new IngestionHealthLive(
            sp.GetRequiredService<BackfillRunner>(), sp.GetRequiredService<LateSampleRouter>(),
            sp.GetRequiredService<LateRoutingOptions>(), sp.GetRequiredService<GapOptions>(),
            sp.GetRequiredService<AutoBackfillOptions>(), sp.GetRequiredService<AutoBackfillScheduler>(),
            sp.GetRequiredService<HistorianReconciler>(), sp.GetRequiredService<GapDetectorFactory>()));
        services.AddSingleton<IHealthDbReader>(sp => new IngestionHealthDb(sp.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton<IngestionHealthReport>(sp => new IngestionHealthReport(
            sp.GetRequiredService<IHealthLive>(), sp.GetRequiredService<IHealthDbReader>()));
        return services;
    }
}
