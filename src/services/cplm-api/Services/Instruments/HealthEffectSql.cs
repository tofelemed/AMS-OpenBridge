using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Instruments;

/// <remarks>CHG-375 (loop types Phase 6B round 2a): Site / Area (the Overview's plant scope) and Effect (one effect code) filter
/// on the server, so the device-health KPI and its drill-down count the same rows without reading pages in the browser.</remarks>
public sealed record HealthEffectQuery(string? LoopId, string? Unit, DateTime? From, DateTime? To, bool? Applied, int Limit, int Offset,
    string? Site = null, string? Area = null, string? Effect = null);

public sealed record HealthEffectItem(
    string LoopId, string WindowKind, DateTime WindowStart, DateTime WindowEnd, string? HealthMode, bool Applied, string[] Changed,
    string[] Effects, string? WithDiagnosis, string? WithoutDiagnosis);

/// <summary>The 2-week watch review: how many windows and loops health touched, and how often each effect occurred.</summary>
/// <remarks>CHG-375: LinkedLoops = loops of the same plant scope (site / area / unit) with a device link in force now - the
/// denominator the Overview's device-health KPI names. It ignores the loop, period, applied and effect filters.</remarks>
public sealed record HealthEffectSummary(int Windows, int Loops, IReadOnlyDictionary<string, int> ByEffect, int LinkedLoops = 0);

public sealed record HealthEffectPage(int Total, IReadOnlyList<HealthEffectItem> Items, HealthEffectSummary Summary);

/// <summary>CHG-304: cpm.instrument_health_effect - the mirror's upsert and 90-day delete, and the review read.</summary>
public static class HealthEffectSql
{
    /// <summary>Upsert on (loop, window kind, window end); an older emission never overwrites a newer one.</summary>
    public static async Task UpsertAsync(NpgsqlDataSource db, HealthEffect e, string payload, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO cpm.instrument_health_effect (loop_id, window_kind, window_start, window_end, health_mode, applied, changed, effects,
                with_diagnosis, without_diagnosis, payload, emitted_at, received_at)
            VALUES (@LoopId, @WindowKind, @WindowStart, @WindowEnd, @HealthMode, @Applied, @Changed, @Effects, @WithDiagnosis,
                @WithoutDiagnosis, @payload::jsonb, @EmittedAt, NOW())
            ON CONFLICT (loop_id, window_kind, window_end) DO UPDATE SET window_start = EXCLUDED.window_start,
                health_mode = EXCLUDED.health_mode, applied = EXCLUDED.applied, changed = EXCLUDED.changed, effects = EXCLUDED.effects,
                with_diagnosis = EXCLUDED.with_diagnosis, without_diagnosis = EXCLUDED.without_diagnosis, payload = EXCLUDED.payload,
                emitted_at = EXCLUDED.emitted_at, received_at = NOW()
            WHERE EXCLUDED.emitted_at >= cpm.instrument_health_effect.emitted_at
            """, new
        {
            e.LoopId, e.WindowKind, e.WindowStart, e.WindowEnd, e.HealthMode, e.Applied, e.Changed, e.Effects, e.WithDiagnosis,
            e.WithoutDiagnosis, payload, e.EmittedAt,
        }, cancellationToken: ct));
    }

    /// <summary>Deletes the effect rows whose window ended more than 90 days ago.</summary>
    public static async Task<int> PruneAsync(NpgsqlDataSource db, DateTime now, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition("DELETE FROM cpm.instrument_health_effect WHERE window_end < @cut",
            new { cut = now - HealthEffectRecord.Retention }, cancellationToken: ct));
    }

    private const string Where = """
        WHERE (@loopId::text IS NULL OR lower(e.loop_id) = lower(@loopId))
          AND (@unit::text IS NULL OR EXISTS (SELECT 1 FROM cpm.loop_registry r WHERE r.loop_id = e.loop_id AND lower(r.unit) = lower(@unit)))
          AND (@site::text IS NULL OR EXISTS (SELECT 1 FROM cpm.loop_registry r WHERE r.loop_id = e.loop_id AND lower(r.site) = lower(@site)))
          AND (@area::text IS NULL OR EXISTS (SELECT 1 FROM cpm.loop_registry r WHERE r.loop_id = e.loop_id AND lower(r.area) = lower(@area)))
          AND (@effect::text IS NULL OR @effect = ANY(e.effects))
          AND (@from::timestamptz IS NULL OR e.window_end >= @from)
          AND (@to::timestamptz IS NULL OR e.window_end <= @to)
          AND (@applied::boolean IS NULL OR e.applied = @applied)
        """;

    /// <summary>Newest first, with the total and the summary over the whole filtered set.</summary>
    public static async Task<HealthEffectPage> QueryAsync(NpgsqlDataSource db, HealthEffectQuery q, CancellationToken ct)
    {
        await InstrumentHealthSchema.EnsureAsync(db, ct);
        await using var conn = await db.OpenConnectionAsync(ct);
        var args = new
        {
            loopId = Blank(q.LoopId), unit = Blank(q.Unit), from = q.From, to = q.To, applied = q.Applied,
            site = Blank(q.Site), area = Blank(q.Area), effect = Blank(q.Effect),
            limit = Math.Clamp(q.Limit, 1, 1000), offset = Math.Max(0, q.Offset),
        };
        var (total, loops) = await conn.QuerySingleAsync<(int, int)>(
            $"SELECT count(*)::int, count(DISTINCT e.loop_id)::int FROM cpm.instrument_health_effect e {Where}", args);
        var byEffect = (await conn.QueryAsync<(string Effect, int Count)>($"""
                SELECT x.effect, count(*)::int FROM cpm.instrument_health_effect e CROSS JOIN LATERAL unnest(e.effects) AS x(effect)
                {Where} GROUP BY x.effect ORDER BY x.effect
                """, args))
            .ToDictionary(r => r.Effect, r => r.Count, StringComparer.Ordinal);
        // CHG-330 (6B lab fix): Npgsql reports text[] columns as System.Array, so Dapper cannot match the record's constructor
        // (string[] parameters); read into a settable row and build the record from it.
        var items = (await conn.QueryAsync<EffectRow>($"""
            SELECT e.loop_id AS LoopId, e.window_kind AS WindowKind, e.window_start AS WindowStart, e.window_end AS WindowEnd,
                   e.health_mode AS HealthMode, e.applied AS Applied, e.changed AS Changed, e.effects AS Effects,
                   e.with_diagnosis AS WithDiagnosis, e.without_diagnosis AS WithoutDiagnosis
            FROM cpm.instrument_health_effect e {Where}
            ORDER BY e.window_end DESC, e.loop_id, e.window_kind LIMIT @limit OFFSET @offset
            """, args)).Select(r => r.ToItem()).ToList();
        var linked = await conn.ExecuteScalarAsync<int>("""
            SELECT count(DISTINCT l.loop_id)::int
            FROM cpm.instrument_link l JOIN cpm.loop_registry r ON r.loop_id = l.loop_id
            WHERE l.valid_from <= NOW() AND (l.valid_to IS NULL OR l.valid_to > NOW())
              AND (@site::text IS NULL OR lower(r.site) = lower(@site))
              AND (@area::text IS NULL OR lower(r.area) = lower(@area))
              AND (@unit::text IS NULL OR lower(r.unit) = lower(@unit))
            """, args);
        return new HealthEffectPage(total, items, new HealthEffectSummary(total, loops, byEffect, linked));
    }

    private sealed class EffectRow
    {
        public string LoopId { get; set; } = "";
        public string WindowKind { get; set; } = "";
        public DateTime WindowStart { get; set; }
        public DateTime WindowEnd { get; set; }
        public string? HealthMode { get; set; }
        public bool Applied { get; set; }
        public string[]? Changed { get; set; }
        public string[]? Effects { get; set; }
        public string? WithDiagnosis { get; set; }
        public string? WithoutDiagnosis { get; set; }

        public HealthEffectItem ToItem() => new(LoopId, WindowKind, WindowStart, WindowEnd, HealthMode, Applied, Changed ?? [],
            Effects ?? [], WithDiagnosis, WithoutDiagnosis);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
