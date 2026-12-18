using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;

namespace Traverse.CplmApi.Services.Instruments;

public sealed record ReseedResult(int Devices, int Records, int Delivered);

/// <summary>
/// CHG-307: POST /instruments/reseed-engine. Reads every device with a live PRM state (cpm.instrument_state) and, per device,
/// the tenant / site / source / scan interval of its last PRM ledger row, then sends <see cref="EngineReseed.Records"/> to the
/// instrument health topic (key = tag key). Plant step after a fresh Flink start.
/// </summary>
public sealed class EngineReseedService
{
    private readonly NpgsqlDataSource _db;
    private readonly IInstrumentRecordSink _sink;
    private readonly string _topic;

    public EngineReseedService([FromKeyedServices("cplm")] NpgsqlDataSource db, IInstrumentRecordSink sink, IOptions<CplmOptions> options)
    {
        _db = db; _sink = sink; _topic = options.Value.InstrumentHealthTopic;
    }

    public async Task<ReseedResult> ReseedAsync(DateTimeOffset now, CancellationToken ct)
    {
        await InstrumentSchema.EnsureAsync(_db, ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        var states = (await InstrumentReadSql.StatesAsync(conn))
            .Where(kv => kv.Value.StateSource == PrmStateRule.SourcePrm && kv.Value.LastRealAt is not null && kv.Value.State is not null)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        if (states.Count == 0) return new ReseedResult(0, 0, 0);
        var tags = states.Select(kv => kv.Key).ToArray();
        var origins = (await conn.QueryAsync<(string Device, string Tenant, string Site, string Source, string? Scan)>("""
                SELECT DISTINCT ON (device_id) device_id, tenant_id, site, source_id, payload->'observation'->>'scan_interval_s'
                FROM cpm.instrument_health_observation
                WHERE producer_id = 'cpa-prm-adapter' AND device_id = ANY(@tags) AND NOT ('SEED' = ANY(gateway_flags))
                ORDER BY device_id, received_at DESC
                """, new { tags }))
            .ToDictionary(r => r.Device, r => new ReseedOrigin(r.Tenant, r.Site, r.Source,
                int.TryParse(r.Scan, out var scan) && scan > 0 ? scan : ReseedOrigin.Default.ScanIntervalSeconds), StringComparer.Ordinal);
        var records = states
            .SelectMany(kv => EngineReseed.Records(kv.Key, kv.Value, origins.GetValueOrDefault(kv.Key) ?? ReseedOrigin.Default, now))
            .ToList();
        var delivered = await _sink.SendAsync(_topic, records, ct);
        return new ReseedResult(states.Count, records.Count, delivered);
    }
}
