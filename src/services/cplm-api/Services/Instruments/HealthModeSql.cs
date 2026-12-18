using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>One row of cpm.instrument_health_mode (the site row has scope_key '*').</summary>
public sealed record HealthModeRow(string ScopeKind, string ScopeKey, string Mode, string ChangedBy, DateTime ChangedAt, string? Note);

/// <summary>The site row and the unit overrides as they stand.</summary>
public sealed record HealthModeState(HealthModeRow? Site, IReadOnlyDictionary<string, HealthModeRow> Units)
{
    /// <summary>The unit's override row (unit names compare without regard to case).</summary>
    public HealthModeRow? Override(string? unit) =>
        unit is null ? null : Units.TryGetValue(unit, out var r) ? r : null;

    public string EffectiveFor(string? unit) => HealthModeRules.Effective(Site?.Mode, Override(unit)?.Mode);
}

/// <summary>When watching began (earliest open link) and how many loops have an open link: the site and per unit.</summary>
public sealed record WatchFacts(DateTime? SiteFirst, int SiteLoops, IReadOnlyDictionary<string, (DateTime? First, int Loops)> Units);

/// <summary>CHG-304: the shared reads of the health-mode tables (a handful of rows).</summary>
public static class HealthModeSql
{
    public static async Task<HealthModeState> StateAsync(NpgsqlConnection conn, NpgsqlTransaction? tx = null)
    {
        var rows = (await conn.QueryAsync<HealthModeRow>("""
            SELECT scope_kind AS ScopeKind, scope_key AS ScopeKey, mode AS Mode, changed_by AS ChangedBy, changed_at AS ChangedAt, note AS Note
            FROM cpm.instrument_health_mode
            """, transaction: tx)).ToList();
        var units = new Dictionary<string, HealthModeRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows.Where(r => r.ScopeKind == HealthModeRules.Unit)) units[r.ScopeKey] = r;
        return new HealthModeState(rows.FirstOrDefault(r => r.ScopeKind == HealthModeRules.Site), units);
    }

    public const string HistoryColumns = """
        id AS Id, scope_kind AS ScopeKind, scope_key AS ScopeKey, mode_from AS ModeFrom, mode_to AS ModeTo, changed_by AS ChangedBy,
        changed_at AS ChangedAt, note AS Note, acknowledged_short_watch AS AcknowledgedShortWatch
        """;

    /// <summary>The whole history, oldest first (the timeline input).</summary>
    public static async Task<List<HealthModeChange>> HistoryAsync(NpgsqlConnection conn, NpgsqlTransaction? tx = null) =>
        (await conn.QueryAsync<HealthModeChange>($"SELECT {HistoryColumns} FROM cpm.instrument_health_mode_history ORDER BY changed_at, id",
            transaction: tx)).ToList();

    /// <summary>
    /// When watching began, per unit (null key = the whole site): the earliest open link of the unit's loops. A link counts from
    /// when CPA could watch it: its start, or its creation when it was entered with an earlier (installation) date.
    /// </summary>
    public static async Task<WatchFacts> WatchedSinceAsync(NpgsqlConnection conn)
    {
        var rows = await conn.QueryAsync<(string? Unit, DateTime? First, int Loops)>("""
            SELECT r.unit, min(GREATEST(l.valid_from, l.created_at)), count(DISTINCT l.loop_id)::int
            FROM cpm.instrument_link l JOIN cpm.loop_registry r ON r.loop_id = l.loop_id
            WHERE l.valid_from <= NOW() AND (l.valid_to IS NULL OR l.valid_to > NOW())
            GROUP BY r.unit
            """);
        var units = new Dictionary<string, (DateTime? First, int Loops)>(StringComparer.OrdinalIgnoreCase);
        DateTime? site = null;
        var siteLoops = 0;
        foreach (var (unit, first, loops) in rows)
        {
            if (first is { } f && (site is null || f < site)) site = f;
            siteLoops += loops;
            if (unit is not null) units[unit] = (first, loops);
        }
        return new WatchFacts(site, siteLoops, units);
    }
}
