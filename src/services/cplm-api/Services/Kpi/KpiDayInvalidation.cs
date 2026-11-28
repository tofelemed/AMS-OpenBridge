// CHG-233 (data-gap backfill, Task 3.5): the stored KPI days follow a recalculation. When a recalculation finishes,
// BackfillRecalcMonitor lists the plant days of its windows in analytics.cplm_kpi_day_invalidation (72_ / cpm-24). The hourly
// KPI-daily pass (FleetKpiDaily.RunOnceAsync) reads the list and, per row:
//   - day inside the re-store window and the row older than the settle time -> the day is stored again; the row is deleted
//     inside the transaction that stores the day's last window (up to the invalidated_at the pass read, so a newer
//     recalculation's renewal survives);
//   - day older than the re-store window (gate-result retention - 1 = 13 days: its results are gone) -> row deleted, no store;
//   - otherwise (inside the settle time, or a day that has not ended and settled yet) -> kept for a later pass.
// A database without the table (72_ not applied) reads as an empty list: the KPI daily job works as before.
using Dapper;
using Npgsql;
using Traverse.CplmApi.Data;

namespace Traverse.CplmApi.Services.Kpi;

public static class KpiDayInvalidation
{
    /// <summary>One row of analytics.cplm_kpi_day_invalidation.</summary>
    public sealed record Row(DateOnly Day, DateTimeOffset InvalidatedAt);

    /// <summary>What a pass does with the list: Due = day -> the invalidated_at to delete up to; Dropped = days deleted unstored.</summary>
    public sealed record Plan(IReadOnlyDictionary<DateOnly, DateTimeOffset> Due, IReadOnlyList<DateOnly> Dropped)
    {
        public static readonly Plan None = new(new Dictionary<DateOnly, DateTimeOffset>(), Array.Empty<DateOnly>());
    }

    /// <summary>The decision for a pass that stores the ended days [<paramref name="first"/>, <paramref name="last"/>].</summary>
    public static Plan Decide(IEnumerable<Row> rows, DateOnly first, DateOnly last, DateTimeOffset now, TimeSpan settle)
    {
        var due = new Dictionary<DateOnly, DateTimeOffset>();
        var dropped = new List<DateOnly>();
        foreach (var r in rows)
        {
            if (r.Day < first) dropped.Add(r.Day);
            else if (r.Day <= last && r.InvalidatedAt + settle <= now) due[r.Day] = r.InvalidatedAt;
        }
        dropped.Sort();
        return new Plan(due, dropped);
    }

    /// <summary>True for the window whose store deletes the day's row: the last one stored (KpiThresholds.Windows order).</summary>
    public static bool ClearsWith(string windowKind) => windowKind == KpiThresholds.Windows[^1];

    private sealed class DbRow
    {
        public string Day { get; set; } = "";
        public DateTime InvalidatedAt { get; set; }
    }

    /// <summary>The whole list (a handful of rows); null when the table does not exist (72_ / cpm-24 not applied).</summary>
    public static async Task<IReadOnlyList<Row>?> ReadAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        if (await conn.ExecuteScalarAsync<string?>("SELECT to_regclass('analytics.cplm_kpi_day_invalidation')::text") is null) return null;
        var rows = await conn.QueryAsync<DbRow>(new CommandDefinition(FleetKpiDailySql.Invalidations, cancellationToken: ct));
        return rows.Select(r => new Row(DateOnly.ParseExact(r.Day, "yyyy-MM-dd"),
            new DateTimeOffset(DateTime.SpecifyKind(r.InvalidatedAt, DateTimeKind.Utc)))).ToList();
    }

    /// <summary>Deletes the rows of days past the re-store window; returns how many went.</summary>
    public static async Task<int> DropAsync(NpgsqlDataSource db, IReadOnlyList<DateOnly> days, CancellationToken ct)
    {
        if (days.Count == 0) return 0;
        await using var conn = await db.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition(FleetKpiDailySql.DropInvalidations,
            new { days = days.Select(d => d.ToString("yyyy-MM-dd")).ToArray() }, cancellationToken: ct));
    }
}
