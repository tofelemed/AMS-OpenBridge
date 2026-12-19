using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Data;

/// <summary>One window kind's newest KPI rows for a loop.</summary>
public sealed record KpiSlice(string Tier, int Count, IReadOnlyList<dynamic> Samples);

/// <summary>
/// CHG-024 — GET /loops/{id}/kpis/latest?resolutions=…: the Windows comparator's six
/// per-kind reads answered in one request. Same SQL as the single read (KpiSql), one
/// indexed query per kind on one connection; the HTTP fan-out is what goes away.
/// </summary>
public static class KpiReads
{
    public static async Task<Dictionary<string, KpiSlice>> LatestByResolutionAsync(
        NpgsqlConnection conn, string loopId, IReadOnlyList<(string Kind, bool IsLong)> kinds, int limit)
    {
        var result = new Dictionary<string, KpiSlice>(StringComparer.Ordinal);
        // CHG-429: the loop's not-usable PV time, read once for every short kind (Postgres only: bounded by the
        // oldest short window the loop still has there). Empty for a loop without it = the unchanged reads.
        var mask = kinds.Any(k => !k.IsLong)
            ? await PvHealthMask.LoadAsync(conn, loopId, null, null, floorAtStoredRows: true)
            : Array.Empty<PvMaskSpan>();
        foreach (var (kind, isLong) in kinds)
        {
            var (sql, param) = isLong
                ? ((string, object))(KpiSql.Long, new { loopId, resolution = kind, from = (DateTimeOffset?)null, to = (DateTimeOffset?)null, limit, before = (DateTimeOffset?)null })
                : ShortQuery(mask, loopId, kind, null, null, null, limit);
            var rows = (await conn.QueryAsync(sql, param)).ToList();
            result[kind] = new KpiSlice(isLong ? "long" : "short", rows.Count, rows);
        }
        return result;
    }

    /// <summary>
    /// CHG-429: the short read and its parameters - <see cref="KpiSql.Short"/> when the loop has no masked PV span
    /// (every loop without a linked, unusable PV: byte-identical rows), else <see cref="KpiSql.ShortMasked"/>.
    /// </summary>
    public static (string Sql, object Param) ShortQuery(IReadOnlyList<PvMaskSpan> mask, string loopId, string resolution,
        DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset? before, int limit) =>
        mask.Count == 0
            ? (KpiSql.Short, new { loopId, resolution, from, to, limit, before })
            : (KpiSql.ShortMasked, new
            {
                loopId, resolution, from, to, limit, before,
                maskFrom = PvHealthMask.Froms(mask), maskTo = PvHealthMask.Tos(mask),
            });

    /// <summary>
    /// CHG-429: the PV mask range a short read can touch - windows end in [from, min(to, before)] and are at most the
    /// kind's length long. Lower bound null = unbounded (the historian may serve older windows).
    /// </summary>
    public static (DateTime? Lo, DateTime? Hi) MaskRange(string resolution, DateTimeOffset? from, DateTimeOffset? to,
        DateTimeOffset? before)
    {
        DateTime? lo = from is DateTimeOffset f ? f.UtcDateTime - (PvHealthMask.WindowLength(resolution) ?? TimeSpan.Zero) : null;
        DateTime? hi = to?.UtcDateTime.AddMilliseconds(1);
        if (before is DateTimeOffset b && (hi is null || b.UtcDateTime < hi)) hi = b.UtcDateTime;
        return (lo, hi);
    }
}
