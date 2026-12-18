using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>CHG-305: publishes the cplm.loop.binding attribute built from the instrument links (replaces the v2.5 publisher).</summary>
public interface IInstrumentBindingPublisher
{
    /// <summary>The given loops, and with <paramref name="withPartners"/> their cascade partners (whose dependencies name them).
    /// Returns the number of loops sent.</summary>
    Task<int> PublishAsync(IReadOnlyList<string> loopIds, bool withPartners, CancellationToken ct);

    /// <summary>Every loop of a unit (its health mode changed).</summary>
    Task<int> PublishUnitAsync(string unit, CancellationToken ct);

    /// <summary>Every loop with a link, their cascade partners, and every loop the old binding table names (so the old value is
    /// overwritten, possibly with an empty list).</summary>
    Task<int> PublishAllAsync(CancellationToken ct);
}

/// <summary>
/// CHG-305 (loop types H2, owner decision O-6): reads, per batch of loops, the links, the cascade structures, the partners' links,
/// the units and the health-mode history in a few set-based queries, builds each value with <see cref="BindingProjection"/>
/// and sends them to the compacted metadata topic under the old key (loop|binding) and envelope. A broker problem is logged,
/// never thrown: the write that triggered it is committed and POST /instruments/republish-bindings resends everything.
/// </summary>
public sealed class InstrumentBindingPublisher : IInstrumentBindingPublisher
{
    private const int Batch = 500;
    private readonly NpgsqlDataSource _db;
    private readonly IInstrumentRecordSink _sink;
    private readonly string _topic;
    private readonly ILogger<InstrumentBindingPublisher> _logger;

    public InstrumentBindingPublisher([FromKeyedServices("cplm")] NpgsqlDataSource db, IInstrumentRecordSink sink,
        IOptions<CpmRegistryOptions> registry, ILogger<InstrumentBindingPublisher> logger)
    {
        _db = db; _sink = sink; _topic = registry.Value.MetadataTopic; _logger = logger;
    }

    /// <summary>Cascades a loop is in that the engine may use: CONFIRMED, or RETIRED after being confirmed (history).</summary>
    public const string CascadeFilter = "s.kind = 'CASCADE' AND s.confirmed_at IS NOT NULL AND s.status IN ('CONFIRMED', 'RETIRED')";

    private const string LinkSelect = """
        SELECT link_id AS LinkId, loop_id AS LoopId, signal_role AS SignalRole, tag_key AS TagKey, link_kind AS Kind,
               valid_from AS ValidFrom, valid_to AS ValidTo
        FROM cpm.instrument_link WHERE loop_id = ANY(@ids)
        """;

    public async Task<int> PublishAsync(IReadOnlyList<string> loopIds, bool withPartners, CancellationToken ct)
    {
        var ids = loopIds.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return 0;
        await InstrumentHealthSchema.EnsureAsync(_db, ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        if (withPartners) ids = ids.Union(await PartnersAsync(conn, ids), StringComparer.Ordinal).ToList();
        var sent = 0;
        foreach (var chunk in ids.Chunk(Batch)) sent += await PublishChunkAsync(conn, chunk, ct);
        return sent;
    }

    public async Task<int> PublishUnitAsync(string unit, CancellationToken ct)
    {
        List<string> ids;
        await using (var conn = await _db.OpenConnectionAsync(ct))
            ids = (await conn.QueryAsync<string>("SELECT loop_id FROM cpm.loop_registry WHERE lower(unit) = lower(@unit)", new { unit })).ToList();
        return await PublishAsync(ids, withPartners: false, ct);
    }

    public async Task<int> PublishAllAsync(CancellationToken ct)
    {
        await InstrumentHealthSchema.EnsureAsync(_db, ct);
        List<string> ids;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        {
            ids = (await conn.QueryAsync<string>("""
                SELECT loop_id FROM cpm.instrument_link
                UNION SELECT loop_id FROM cpm.signal_device_binding_history
                """)).ToList();
        }
        var sent = await PublishAsync(ids, withPartners: true, ct);
        _logger.LogInformation("Published instrument bindings for {Count} loop(s)", sent);
        return sent;
    }

    private static async Task<List<string>> PartnersAsync(NpgsqlConnection conn, IReadOnlyList<string> ids) =>
        (await conn.QueryAsync<string>($"""
            SELECT DISTINCT p.loop_id
            FROM cpm.control_structure_member m
            JOIN cpm.control_structure s ON s.structure_id = m.structure_id
            JOIN cpm.control_structure_member p ON p.structure_id = m.structure_id AND p.loop_id <> m.loop_id
            WHERE m.loop_id = ANY(@ids) AND {CascadeFilter}
            """, new { ids = ids.ToArray() })).ToList();

    private async Task<int> PublishChunkAsync(NpgsqlConnection conn, string[] ids, CancellationToken ct)
    {
        var units = (await conn.QueryAsync<(string LoopId, string? Unit)>(
                "SELECT loop_id, unit FROM cpm.loop_registry WHERE loop_id = ANY(@ids)", new { ids }))
            .ToDictionary(r => r.LoopId, r => r.Unit, StringComparer.Ordinal);
        var cascadeRows = (await conn.QueryAsync<(string LoopId, Guid StructureId, DateTime ValidFrom, DateTime? ValidTo, string Partner)>($"""
            SELECT m.loop_id, s.structure_id, s.valid_from, s.valid_to, p.loop_id
            FROM cpm.control_structure_member m
            JOIN cpm.control_structure s ON s.structure_id = m.structure_id
            JOIN cpm.control_structure_member p ON p.structure_id = m.structure_id AND p.loop_id <> m.loop_id
            WHERE m.loop_id = ANY(@ids) AND {CascadeFilter}
            """, new { ids })).ToList();
        var partners = cascadeRows.Select(r => r.Partner).Distinct(StringComparer.Ordinal);
        var all = (await conn.QueryAsync<ProjectionLink>(LinkSelect, new { ids = ids.Union(partners, StringComparer.Ordinal).ToArray() })).ToList();
        var linksByLoop = all.GroupBy(l => l.LoopId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ProjectionLink>)g.ToList(), StringComparer.Ordinal);
        var state = await HealthModeSql.StateAsync(conn);
        var history = await HealthModeSql.HistoryAsync(conn);

        var records = new List<KeyValuePair<string, string>>(ids.Length);
        foreach (var loop in ids)
        {
            var unit = units.GetValueOrDefault(loop);
            var cascades = cascadeRows.Where(r => r.LoopId == loop).GroupBy(r => r.StructureId)
                .Select(g => new ProjectionCascade(g.Key, g.First().ValidFrom, g.First().ValidTo, g.Select(r => r.Partner).ToList()))
                .ToList();
            var bindings = BindingProjection.Bindings(loop, linksByLoop.GetValueOrDefault(loop) ?? Array.Empty<ProjectionLink>(),
                cascades, linksByLoop);
            var value = BindingProjection.ValueJson(loop, unit, state.EffectiveFor(unit), HealthModeRules.Timeline(unit, history), bindings);
            records.Add(new(BindingProjection.Key(loop), BindingProjection.Envelope(loop, value)));
        }
        var delivered = await _sink.SendAsync(_topic, records, ct);
        if (delivered < records.Count)
            _logger.LogWarning("Instrument bindings: {Delivered} of {Count} loop(s) delivered (republish-bindings resends)", delivered, records.Count);
        return delivered;
    }
}

/// <summary>Hooks that must never fail the change that triggered them.</summary>
public static class BindingPublishHooks
{
    public static async Task<int> TryPublishAsync(this IInstrumentBindingPublisher? publisher, IReadOnlyList<string> loopIds, bool withPartners,
        ILogger logger, CancellationToken ct)
    {
        if (publisher is null || loopIds.Count == 0) return 0;
        try { return await publisher.PublishAsync(loopIds, withPartners, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Change saved; publishing the instrument bindings of {Count} loop(s) failed (republish-bindings retries it)", loopIds.Count);
            return 0;
        }
    }
}
