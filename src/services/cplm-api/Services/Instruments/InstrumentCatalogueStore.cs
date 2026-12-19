using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Instruments;

public sealed record InstrumentListQuery(string? Area, string? Unit, string? State, string? Type, bool? Linked, string? Search,
    int Limit, int Offset);

public sealed record InstrumentDetail(InstrumentListItem Item, IReadOnlyList<InstrumentLinkView> AllLinks);

public sealed record PrmHistoryRow(string ObservationId, DateTime? ObservedAt, DateTime ReceivedAt, string? State, bool CommLoss,
    string? FaultCode, string? FaultDescription);

public sealed record ImportResult(Guid? ImportId, bool Applied, ImportPlan Plan);

/// <summary>
/// CHG-280 / CHG-281 (H1.1, H1.2): the instrument catalogue keyed by tag, its change history, and the CSV import (dry run,
/// then apply in one serialised transaction). Re-import updates; a device the file no longer lists is kept and marked, never
/// deleted. The import's health column gives a starting state ("from import") only where no live PRM state exists.
/// </summary>
public sealed class InstrumentCatalogueStore
{
    private readonly NpgsqlDataSource _db;

    public InstrumentCatalogueStore([FromKeyedServices("cplm")] NpgsqlDataSource db) => _db = db;

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        await InstrumentSchema.EnsureAsync(_db, ct);
        return await _db.OpenConnectionAsync(ct);
    }

    /// <summary>The Instruments page list: every device with its state and its open links, filtered and paged.</summary>
    public async Task<(int Total, IReadOnlyList<InstrumentListItem> Items)> ListAsync(InstrumentListQuery q, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var catalogue = await InstrumentReadSql.CatalogueAsync(conn);
        var inLast = await InstrumentReadSql.InLastImportAsync(conn);
        var states = await InstrumentReadSql.StatesAsync(conn);
        var links = (await InstrumentReadSql.OpenLinksAsync(conn)).ToLookup(l => l.TagKey, StringComparer.Ordinal);
        var search = TagKey.Normalize(q.Search);
        var stateFilter = (q.State ?? "").Trim().ToUpperInvariant();
        var items = catalogue.Values
            .Where(d => Match(q.Area, d.AreaId) && Match(q.Unit, d.UnitId)
                        && (string.IsNullOrWhiteSpace(q.Type) || string.Equals(d.DeviceTypeCode, q.Type.Trim(), StringComparison.OrdinalIgnoreCase))
                        && (search.Length == 0 || d.TagKey.Contains(search, StringComparison.Ordinal))
                        && (q.Linked is null || links[d.TagKey].Any() == q.Linked))
            .Select(d => Item(d, inLast.Contains(d.TagKey), states.GetValueOrDefault(d.TagKey), links[d.TagKey]))
            .Where(i => stateFilter.Length == 0 || StateWord(i) == stateFilter)
            .OrderBy(i => i.Device.TagKey, StringComparer.Ordinal)
            .ToList();
        return (items.Count, items.Skip(Math.Max(0, q.Offset)).Take(Math.Clamp(q.Limit, 1, 1000)).ToList());
    }

    /// <summary>The state filter's words: OK / F / C / S / M, NO_COMM, NOT_CHECKED.</summary>
    public static string StateWord(InstrumentListItem i) =>
        i.Health is null || (i.Health.State is null && !i.Health.NoComm) ? "NOT_CHECKED" : i.Health.NoComm ? "NO_COMM" : i.Health.State!;

    private static bool Match(string? filter, string? value) =>
        string.IsNullOrWhiteSpace(filter) || string.Equals(filter.Trim(), value, StringComparison.OrdinalIgnoreCase);

    private static InstrumentListItem Item(InstrumentRecord d, bool inLast, DeviceState? s, IEnumerable<InstrumentLinkView> links) =>
        new(d, inLast, InstrumentReadSql.View(s, DateTime.UtcNow), links.Select(l => new InstrumentLinkRef(l.LinkId, l.LoopId, l.SignalRole, l.LinkKind)).ToList());

    /// <summary>One device: its state, open links and every link it ever had (null when not in the list).</summary>
    public async Task<InstrumentDetail?> GetAsync(string tag, CancellationToken ct)
    {
        var key = TagKey.Normalize(tag);
        await using var conn = await OpenAsync(ct);
        var d = await InstrumentReadSql.DeviceAsync(conn, key);
        if (d is null) return null;
        var all = (await conn.QueryAsync<InstrumentLinkView>(
            $"SELECT {InstrumentReadSql.LinkColumns} FROM cpm.instrument_link WHERE tag_key = @key ORDER BY valid_from DESC", new { key })).ToList();
        var inLast = await conn.ExecuteScalarAsync<bool>("SELECT in_last_import FROM cpm.instrument WHERE tag_key = @key", new { key });
        var states = await InstrumentReadSql.StatesAsync(conn);
        var now = DateTime.UtcNow;
        return new InstrumentDetail(Item(d, inLast, states.GetValueOrDefault(key), all.Where(l => l.IsOpen(now))), all);
    }

    /// <summary>The catalogue changes of one device, newest first.</summary>
    public async Task<IReadOnlyList<InstrumentHistoryRow>?> HistoryAsync(string tag, CancellationToken ct)
    {
        var key = TagKey.Normalize(tag);
        await using var conn = await OpenAsync(ct);
        if (await InstrumentReadSql.DeviceAsync(conn, key) is null) return null;
        return (await conn.QueryAsync<InstrumentHistoryRow>("""
            SELECT history_id AS HistoryId, action AS Action, changes::text AS Changes, import_id AS ImportId, actor AS Actor, at AS At
            FROM cpm.instrument_history WHERE tag_key = @key ORDER BY at DESC, history_id DESC LIMIT 500
            """, new { key })).ToList();
    }

    /// <summary>The PRM rows received for a tag (the ledger the health mirror keeps), newest first.</summary>
    public async Task<IReadOnlyList<PrmHistoryRow>> PrmHistoryAsync(string tag, int limit, CancellationToken ct)
    {
        var key = TagKey.Normalize(tag);
        await using var conn = await OpenAsync(ct);
        return (await conn.QueryAsync<PrmHistoryRow>("""
            SELECT observation_id AS ObservationId, observed_at AS ObservedAt, received_at AS ReceivedAt,
                   payload->'gateway'->'prm'->>'state' AS State,
                   COALESCE((payload->'gateway'->'prm'->>'comm_loss')::boolean, FALSE) AS CommLoss,
                   payload->'gateway'->'prm'->>'fault_code' AS FaultCode,
                   payload->'gateway'->'prm'->>'fault_description' AS FaultDescription
            FROM cpm.instrument_health_observation
            WHERE device_id = @key AND producer_id = 'cpa-prm-adapter'
            ORDER BY observed_at DESC NULLS LAST, received_at DESC
            LIMIT @limit
            """, new { key, limit = Math.Clamp(limit, 1, 1000) })).ToList();
    }

    /// <summary>What the file would do, changing nothing.</summary>
    public async Task<ImportPlan> DryRunAsync(string csv, CancellationToken ct)
    {
        var file = InstrumentCsv.Read(csv);
        await using var conn = await OpenAsync(ct);
        return InstrumentImportPlanner.Plan(file, await InstrumentReadSql.CatalogueAsync(conn));
    }

    /// <summary>Plans again against the catalogue as it is now (under a lock) and stores the result in one transaction.</summary>
    public async Task<ImportResult> ApplyAsync(string csv, string? fileName, string actor, CancellationToken ct)
    {
        var file = InstrumentCsv.Read(csv);
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtext('cpm.instrument_import'))", transaction: tx);
        var catalogue = await InstrumentReadSql.CatalogueAsync(conn, tx);
        var inLast = await InstrumentReadSql.InLastImportAsync(conn, tx);
        var plan = InstrumentImportPlanner.Plan(file, catalogue);
        var importId = Guid.NewGuid();
        await conn.ExecuteAsync("""
            INSERT INTO cpm.instrument_import (import_id, file_name, file_sha256, counts, actor)
            VALUES (@importId, @fileName, @sha, @counts::jsonb, @actor)
            """, new
        {
            importId, fileName = Cut(fileName, 255), actor,
            sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(csv))).ToLowerInvariant(),
            counts = JsonSerializer.Serialize(plan.Counts),
        }, tx);
        var keys = new List<string>();
        foreach (var row in plan.Rows.Where(r => r.Record is not null))
        {
            var r = row.Record!;
            keys.Add(r.TagKey);
            if (row.Outcome != ImportOutcomes.Unchanged)
            {
                await UpsertAsync(conn, tx, r, importId, actor);
                var added = !catalogue.ContainsKey(r.TagKey);
                var action = added ? "ADD" : row.Outcome == ImportOutcomes.Decommissioned ? "DECOMMISSION" : "CHANGE";
                var changes = added ? InstrumentImportPlanner.Diff(Blank(r.TagKey), r) : row.Changes;
                await History(conn, tx, r.TagKey, action, changes, importId, actor);
            }
            var seed = PrmStateRule.SeedFromImport(await InstrumentStateSql.LockAsync(conn, tx, r.TagKey), r.ImportedHealth, r.ImportedHealthAt);
            if (seed is not null) await InstrumentStateSql.UpsertAsync(conn, tx, r.TagKey, seed);
        }
        foreach (var gone in plan.NotInFile.Where(inLast.Contains))
            await History(conn, tx, gone, "NOT_IN_FILE", new Dictionary<string, FieldChange>(), importId, actor);
        await conn.ExecuteAsync("""
            UPDATE cpm.instrument SET in_last_import = (tag_key = ANY(@keys)),
                last_import_id = CASE WHEN tag_key = ANY(@keys) THEN @importId ELSE last_import_id END
            """, new { keys = keys.ToArray(), importId }, tx);
        await tx.CommitAsync(ct);
        return new ImportResult(importId, true, plan);
    }

    private static InstrumentRecord Blank(string key) => new(key, "", null, null, null, null, null, null, null, null, null, null);

    private static Task UpsertAsync(NpgsqlConnection conn, NpgsqlTransaction tx, InstrumentRecord r, Guid importId, string actor) =>
        conn.ExecuteAsync("""
            INSERT INTO cpm.instrument (tag_key, tag_name, device_id, device_type_code, manufacturer_name, model_number, protocol,
                area_id, unit_id, lifecycle_status, imported_health, imported_health_at, in_last_import, last_import_id,
                created_by, updated_by)
            VALUES (@TagKey, @TagName, @DeviceId, @DeviceTypeCode, @ManufacturerName, @ModelNumber, @Protocol, @AreaId, @UnitId,
                @LifecycleStatus, @ImportedHealth, @ImportedHealthAt, TRUE, @importId, @actor, @actor)
            ON CONFLICT (tag_key) DO UPDATE SET tag_name = EXCLUDED.tag_name, device_id = EXCLUDED.device_id,
                device_type_code = EXCLUDED.device_type_code, manufacturer_name = EXCLUDED.manufacturer_name,
                model_number = EXCLUDED.model_number, protocol = EXCLUDED.protocol, area_id = EXCLUDED.area_id,
                unit_id = EXCLUDED.unit_id, lifecycle_status = EXCLUDED.lifecycle_status,
                imported_health = EXCLUDED.imported_health, imported_health_at = EXCLUDED.imported_health_at,
                in_last_import = TRUE, last_import_id = EXCLUDED.last_import_id, updated_by = EXCLUDED.updated_by, updated_at = NOW()
            """, new
        {
            r.TagKey, TagName = Cut(r.TagName, 128), DeviceId = Cut(r.DeviceId, 128), DeviceTypeCode = Cut(r.DeviceTypeCode, 128),
            ManufacturerName = Cut(r.ManufacturerName, 128), ModelNumber = Cut(r.ModelNumber, 128), Protocol = Cut(r.Protocol, 64),
            AreaId = Cut(r.AreaId, 128), UnitId = Cut(r.UnitId, 128), LifecycleStatus = Cut(r.LifecycleStatus, 64),
            r.ImportedHealth, r.ImportedHealthAt, importId, actor,
        }, tx);

    private static Task History(NpgsqlConnection conn, NpgsqlTransaction tx, string key, string action,
        IReadOnlyDictionary<string, FieldChange> changes, Guid importId, string actor) =>
        conn.ExecuteAsync("""
            INSERT INTO cpm.instrument_history (tag_key, action, changes, import_id, actor)
            VALUES (@key, @action, @changes::jsonb, @importId, @actor)
            """, new { key, action, changes = JsonSerializer.Serialize(changes), importId, actor }, tx);

    private static string? Cut(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
