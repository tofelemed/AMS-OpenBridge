using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Instruments;

public sealed record HealthModeRequest(string? Scope, string? Unit, string? Mode, string? Note, bool? AcknowledgeShortWatch);

public sealed record SiteModeView(string Mode, string? ChangedBy, DateTime? ChangedAt, string? Note, int LinkedLoops, DateTime? FirstLinkAt,
    int? WatchDays);

public sealed record UnitModeView(string Unit, string? Override, string Effective, DateTime? Since, int LinkedLoops, DateTime? FirstLinkAt,
    int? WatchDays);

public sealed record HealthModeOverview(SiteModeView Site, IReadOnlyList<UnitModeView> Units, string Default);

/// <summary>A change as stored: the scope, the new value (null = override cleared), whether anything changed.</summary>
public sealed record HealthModeChangeResult(string Scope, string? Unit, string? Mode, string Effective, bool Changed, long? HistoryId);

/// <summary>
/// CHG-304: the watch-only switch. The site row and the unit overrides with their history, written in one transaction
/// (serialised by an advisory lock). The 14-day guard (<see cref="HealthModeRules.EnforceRefusal"/>) is checked inside it.
/// </summary>
public sealed class HealthModeStore
{
    private const long LockKey = 7_426_029_001;
    private readonly NpgsqlDataSource _db;

    public HealthModeStore([FromKeyedServices("cplm")] NpgsqlDataSource db) => _db = db;

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        await InstrumentHealthSchema.EnsureAsync(_db, ct);
        return await _db.OpenConnectionAsync(ct);
    }

    public async Task<HealthModeOverview> OverviewAsync(DateTime now, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var state = await HealthModeSql.StateAsync(conn);
        var watch = await HealthModeSql.WatchedSinceAsync(conn);
        var units = (await conn.QueryAsync<string>(
            "SELECT DISTINCT unit FROM cpm.loop_registry WHERE unit IS NOT NULL AND btrim(unit) <> '' ORDER BY unit")).ToList();
        var site = state.Site;
        var siteView = new SiteModeView(site?.Mode ?? HealthModeRules.Watch, site?.ChangedBy, site?.ChangedAt, site?.Note, watch.SiteLoops,
            watch.SiteFirst, HealthModeRules.WatchDays(watch.SiteFirst, now));
        var unitViews = units.Select(u =>
        {
            var over = state.Override(u);
            var (first, loops) = watch.Units.TryGetValue(u, out var w) ? w : (null, 0);
            return new UnitModeView(u, over?.Mode, state.EffectiveFor(u), over?.ChangedAt ?? site?.ChangedAt, loops, first,
                HealthModeRules.WatchDays(first, now));
        }).ToList();
        return new HealthModeOverview(siteView, unitViews, HealthModeRules.Watch);
    }

    public async Task<IReadOnlyList<HealthModeChange>> HistoryAsync(int limit, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        return (await conn.QueryAsync<HealthModeChange>(
            $"SELECT {HealthModeSql.HistoryColumns} FROM cpm.instrument_health_mode_history ORDER BY changed_at DESC, id DESC LIMIT @limit",
            new { limit = Math.Clamp(limit, 1, 1000) })).ToList();
    }

    /// <summary>Validates and stores a switch. Throws InstrumentValidationException (422) or InstrumentConflictException (409).</summary>
    public async Task<HealthModeChangeResult> SetAsync(HealthModeRequest? req, string actor, DateTime now, CancellationToken ct)
    {
        var (scope, mode) = Check(req);
        var note = Cut(req!.Note?.Trim(), 500);
        var ack = req.AcknowledgeShortWatch == true;
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync("SELECT pg_advisory_xact_lock(@LockKey)", new { LockKey }, tx);
        string key = HealthModeRules.SiteKey, name = "The site";
        if (scope == HealthModeRules.Unit)
        {
            var unit = (req.Unit ?? "").Trim();
            key = await conn.ExecuteScalarAsync<string?>(
                      "SELECT unit FROM cpm.loop_registry WHERE lower(unit) = lower(@unit) ORDER BY unit LIMIT 1", new { unit }, tx)
                  ?? throw new InstrumentValidationException($"No loop belongs to unit '{unit}'.");
            name = $"Unit {key}";
        }
        var state = await HealthModeSql.StateAsync(conn, tx);
        var current = scope == HealthModeRules.Site ? state.Site?.Mode : state.Override(key)?.Mode;
        if (current == mode)
            return new HealthModeChangeResult(scope, Unit(scope, key), mode, state.EffectiveFor(Unit(scope, key)), false, null);
        if (mode == HealthModeRules.Enforce)
        {
            var watch = await HealthModeSql.WatchedSinceAsync(conn);
            var since = scope == HealthModeRules.Site ? watch.SiteFirst : watch.Units.TryGetValue(key, out var w) ? w.First : null;
            if (HealthModeRules.EnforceRefusal(name, since, now, ack) is { } refusal) throw new InstrumentConflictException(refusal);
        }
        if (mode is null)
            await conn.ExecuteAsync("DELETE FROM cpm.instrument_health_mode WHERE scope_kind = @scope AND scope_key = @key", new { scope, key }, tx);
        else
            await conn.ExecuteAsync("""
                INSERT INTO cpm.instrument_health_mode (scope_kind, scope_key, mode, changed_by, changed_at, note)
                VALUES (@scope, @key, @mode, @actor, NOW(), @note)
                ON CONFLICT (scope_kind, scope_key) DO UPDATE SET mode = EXCLUDED.mode, changed_by = EXCLUDED.changed_by,
                    changed_at = EXCLUDED.changed_at, note = EXCLUDED.note
                """, new { scope, key, mode, actor, note }, tx);
        var id = await conn.ExecuteScalarAsync<long>("""
            INSERT INTO cpm.instrument_health_mode_history (scope_kind, scope_key, mode_from, mode_to, changed_by, note, acknowledged_short_watch)
            VALUES (@scope, @key, @current, @mode, @actor, @note, @ack) RETURNING id
            """, new { scope, key, current, mode, actor, note, ack = ack && mode == HealthModeRules.Enforce }, tx);
        var after = await HealthModeSql.StateAsync(conn, tx);
        await tx.CommitAsync(ct);
        return new HealthModeChangeResult(scope, Unit(scope, key), mode, after.EffectiveFor(Unit(scope, key)), true, id);
    }

    /// <summary>Pure request check: scope SITE needs a mode; scope UNIT needs a unit, and a null mode clears the override.</summary>
    public static (string Scope, string? Mode) Check(HealthModeRequest? req)
    {
        if (req is null) throw new InstrumentValidationException("Send the scope (site or unit) and the mode (watch or enforce).");
        var scope = (req.Scope ?? "").Trim().ToUpperInvariant();
        if (scope is not (HealthModeRules.Site or HealthModeRules.Unit))
            throw new InstrumentValidationException("The scope must be the site or one unit.");
        var mode = string.IsNullOrWhiteSpace(req.Mode) ? null : req.Mode.Trim().ToUpperInvariant();
        if (mode is not null && !HealthModeRules.IsMode(mode))
            throw new InstrumentValidationException("The mode must be watch or enforce.");
        if (scope == HealthModeRules.Site && mode is null)
            throw new InstrumentValidationException("Choose watch or enforce for the site.");
        if (scope == HealthModeRules.Unit && string.IsNullOrWhiteSpace(req.Unit))
            throw new InstrumentValidationException("Choose the unit.");
        return (scope, mode);
    }

    private static string? Unit(string scope, string key) => scope == HealthModeRules.Unit ? key : null;
    private static string? Cut(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
