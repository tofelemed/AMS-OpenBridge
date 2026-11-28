// CHG-233 (data-gap backfill, Task 3.5): the KPI days follow a recalculation. When a recalculation finishes, the monitor
// lists the plant days of its windows in analytics.cplm_kpi_day_invalidation; the hourly KPI-daily pass stores such a day
// again once its row is older than the settle time (Cpm:KpiDaily:SettleMinutes, 60), deleting the row in the same
// transaction as the store; rows for days older than the re-store window (gate retention - 1 = 13 days) are deleted
// without storing; rows for days that have not ended yet wait for the day's normal store.
// KpiDayInvalidationTests needs no database. KpiDayInvalidationDbTests runs on a throwaway PLAIN database (fresh install +
// cpm-18 + 72_): tagged "Db", never run by the build lanes.
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.Data;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Kpi;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class KpiDayInvalidationTests
{
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(60);
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T10:00:00Z");
    private static readonly DateOnly Today = new(2026, 11, 28);
    // a pass re-stores the 13 ended days before today (gate retention 14 d - 1)
    private static readonly DateOnly First = Today.AddDays(-13), Last = Today.AddDays(-1);

    private static KpiDayInvalidation.Plan Plan(params KpiDayInvalidation.Row[] rows) =>
        KpiDayInvalidation.Decide(rows, First, Last, Now, Settle);

    [Fact]
    public void Invalidated_day_is_stored_again_after_settle()
    {
        var day = Today.AddDays(-3);
        var plan = Plan(new KpiDayInvalidation.Row(day, Now.AddMinutes(-61)));

        plan.Due.Should().ContainKey(day).WhoseValue.Should().Be(Now.AddMinutes(-61), "the row is deleted only up to what the pass read");
        plan.Dropped.Should().BeEmpty();
        Plan(new KpiDayInvalidation.Row(day, Now.AddMinutes(-60))).Due.Should().ContainKey(day, "exactly the settle time is enough");
    }

    [Fact]
    public void Invalidation_inside_settle_waits()
    {
        var plan = Plan(new KpiDayInvalidation.Row(Today.AddDays(-3), Now.AddMinutes(-59)));

        plan.Due.Should().BeEmpty();
        plan.Dropped.Should().BeEmpty("the row stays for the next pass");
    }

    [Fact]
    public void Day_older_than_13_days_is_dropped()
    {
        var old = Today.AddDays(-14);
        var plan = Plan(new KpiDayInvalidation.Row(old, Now.AddDays(-1)), new KpiDayInvalidation.Row(First, Now.AddDays(-1)));

        plan.Dropped.Should().Equal(old);
        plan.Due.Keys.Should().Equal(First);
    }

    [Fact]
    public void Day_that_has_not_ended_waits_for_its_normal_store()
    {
        var plan = Plan(new KpiDayInvalidation.Row(Today, Now.AddHours(-3)));

        plan.Due.Should().BeEmpty();
        plan.Dropped.Should().BeEmpty("today is stored by the normal pass once it has ended, from the recalculated rows");
    }

    [Fact]
    public void Window_crossing_06_00_invalidates_both_days()
    {
        var shift = PlantClock.Parse("UTC").WithDayStart("06:00");
        // recalculated window ends 05:30 .. 06:30 on 26 Nov: up to 06:00 they belong to the shift day of 25 Nov (06:00 also
        // closes it), from 06:00 to the day of 26 Nov
        var ends = new[] { "05:30", "05:45", "06:00", "06:15", "06:30" }
            .Select(t => DateTimeOffset.Parse($"2026-11-26T{t}:00Z").ToUnixTimeMilliseconds()).ToList();

        var days = BackfillRecalcPlanner.PlantDays(ends, shift, ends[0], ends[^1]);
        days.Should().Equal(new DateOnly(2026, 11, 25), new DateOnly(2026, 11, 26));

        var plan = KpiDayInvalidation.Decide(days.Select(d => new KpiDayInvalidation.Row(d, Now.AddHours(-2))).ToList(),
            First, Last, Now, Settle);
        plan.Due.Keys.Should().BeEquivalentTo(days, "both plant days are stored again");
    }

    [Fact]
    public void Invalidation_row_removed_with_the_store()
    {
        // the row goes in the transaction that stores the day's LAST window: a crash between the two windows leaves it, and the
        // next pass stores both again
        KpiThresholds.Windows.Select(KpiDayInvalidation.ClearsWith).Should().Equal(false, true);
        // only up to the invalidation the pass read: a newer recalculation's row (renewed meanwhile) survives the store
        FleetKpiDailySql.ClearInvalidation.Should().Contain("plant_day = @day::date").And.Contain("invalidated_at <= @upTo");
        FleetKpiDailySql.DropInvalidations.Should().Contain("plant_day = ANY(@days::date[])");
    }
}

/// <summary>The fresh install + cpm-18 (KPI daily) + 72_ (the invalidation list); 72_'s psql \c line is left out.</summary>
public sealed class KpiInvalidationCplmDb : PlainCplmDb
{
    public KpiInvalidationCplmDb() : base("cplm_kpi_invalidation_test") { }

    /// <summary>72_ without its psql \c line (also used by the evidence-archive Db fixture).</summary>
    internal static string Script72Sql() => string.Join('\n', File.ReadAllLines(RepoFile("database", "scripts", "72_cplm_backfill_recalc.sql"))
        .Where(l => !l.TrimStart().StartsWith("\\c", StringComparison.Ordinal)));

    protected override async Task AfterCpm10bAsync()
    {
        await ApplyAsync(RepoFile("scripts", "cpm-18-kpi-daily.sql"));
        await using var conn = await Db.OpenConnectionAsync();
        await conn.ExecuteAsync(Script72Sql());
        await conn.ExecuteAsync("UPDATE analytics.retention_policy SET days = 14 WHERE record_class = 'GATE_RESULTS'");
    }
}

[Trait("Category", "Db")]
public sealed class KpiDayInvalidationDbTests : IClassFixture<KpiInvalidationCplmDb>, IAsyncLifetime
{
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(60);
    private static readonly PlantClock Clock = PlantClock.Utc;
    private readonly KpiInvalidationCplmDb _fx;
    private NpgsqlDataSource Db => _fx.Db;
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    public KpiDayInvalidationDbTests(KpiInvalidationCplmDb fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        await using var conn = await Db.OpenConnectionAsync();
        await conn.ExecuteAsync("TRUNCATE analytics.cplm_kpi_daily, analytics.cplm_kpi_daily_run, analytics.cplm_kpi_day_invalidation");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<FleetKpiDaily.RunResult> RunAsync() =>
        FleetKpiDaily.RunOnceAsync(Db, Clock, new KpiThresholds(), DateTimeOffset.UtcNow, Settle, null, CancellationToken.None);

    private async Task InvalidateAsync(DateOnly day, DateTimeOffset at)
    {
        await using var conn = await Db.OpenConnectionAsync();
        await conn.ExecuteAsync("INSERT INTO analytics.cplm_kpi_day_invalidation (plant_day, invalidated_at) VALUES (@d::date, @at)",
            new { d = day.ToString("yyyy-MM-dd"), at = at.UtcDateTime });
    }

    private async Task<(DateTime Stamp, int Rows)> StateAsync(DateOnly day)
    {
        await using var conn = await Db.OpenConnectionAsync();
        var d = day.ToString("yyyy-MM-dd");
        return (await conn.ExecuteScalarAsync<DateTime>("SELECT max(computed_at) FROM analytics.cplm_kpi_daily_run WHERE day = @d::date", new { d }),
            await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM analytics.cplm_kpi_day_invalidation WHERE plant_day = @d::date", new { d }));
    }

    [Fact]
    public async Task Invalidated_day_is_stored_again_after_settle()
    {
        (await RunAsync()).Computed.Should().BeGreaterThan(0);
        var day = Today.AddDays(-2);
        var before = await StateAsync(day);
        await InvalidateAsync(day, DateTimeOffset.UtcNow.AddMinutes(-61));

        var r = await RunAsync();
        (r.ReStored, r.Computed, r.Recomputed).Should().Be((2, 0, 0), "both windows of the day, nothing else");
        var after = await StateAsync(day);
        after.Stamp.Should().BeAfter(before.Stamp);
        after.Rows.Should().Be(0);
    }

    [Fact]
    public async Task Invalidation_inside_settle_waits()
    {
        await RunAsync();
        var day = Today.AddDays(-2);
        await InvalidateAsync(day, DateTimeOffset.UtcNow.AddMinutes(-10));

        (await RunAsync()).ReStored.Should().Be(0);
        (await StateAsync(day)).Rows.Should().Be(1);
    }

    [Fact]
    public async Task Invalidation_row_removed_with_the_store()
    {
        var day = Today.AddDays(-2);
        var read = DateTimeOffset.UtcNow.AddHours(-2);
        await InvalidateAsync(day, read);
        await FleetKpiDaily.StoreDayAsync(Db, Clock, new KpiThresholds(), day, DateTimeOffset.UtcNow, CancellationToken.None, read);
        (await StateAsync(day)).Rows.Should().Be(0);

        await InvalidateAsync(day, DateTimeOffset.UtcNow);            // a newer recalculation after the pass read the list
        await FleetKpiDaily.StoreDayAsync(Db, Clock, new KpiThresholds(), day, DateTimeOffset.UtcNow, CancellationToken.None, read);
        (await StateAsync(day)).Rows.Should().Be(1, "only the invalidation the pass read is consumed");
    }

    [Fact]
    public async Task A_store_that_fails_keeps_the_invalidation_row()
    {
        var day = Today.AddDays(-2);
        var read = DateTimeOffset.UtcNow.AddHours(-2);
        await InvalidateAsync(day, read);
        // the row's delete is the store transaction's first statement; a window kind longer than
        // cplm_kpi_daily_run.window_kind (varchar 16) then fails the run-row upsert, and the whole transaction rolls back
        var store = () => FleetKpiDaily.StoreDayAsync(Db, Clock, new KpiThresholds { WindowKind = "longer_than_sixteen" }, day,
            DateTimeOffset.UtcNow, CancellationToken.None, read);

        await store.Should().ThrowAsync<PostgresException>();
        (await StateAsync(day)).Rows.Should().Be(1, "the delete went back with the failed store");
    }

    [Fact]
    public async Task Day_older_than_13_days_is_dropped()
    {
        var old = Today.AddDays(-20);
        await InvalidateAsync(old, DateTimeOffset.UtcNow.AddDays(-1));

        (await RunAsync()).Dropped.Should().Be(1);
        var state = await StateAsync(old);
        (state.Stamp, state.Rows).Should().Be((default(DateTime), 0), "deleted, never stored");
    }
}
