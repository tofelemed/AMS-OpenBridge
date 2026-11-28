// CHG-233 (data-gap backfill, Task 3.4): the fill-gaps targets against the real analytics.cplm_gate_results - one query
// for the stored LIVE / flink rows of the range (the newest per window, as the result consumer's lookup picks it), then the
// planner's rule. Needs the traverse_cplm database (CPLM_TEST_DB, Port=5436 on the lab PC): tagged "Db", never run by the
// build lanes. Rows are tagged by loop id and removed.
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillRecalcPlannerDbTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_RECALC_TARGETS_LOOP";
    private static readonly DateTime M1 = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime M2 = M1.AddMinutes(15);
    private NpgsqlDataSource _db = null!;

    public Task InitializeAsync() { _db = NpgsqlDataSource.Create(TestDb.ConnectionString()); return Task.CompletedTask; }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_results WHERE loop_id = @Loop", new { Loop });
        await _db.DisposeAsync();
    }

    private async Task Seed(string kind, DateTime end, string diagnosis, string purpose = "LIVE", string source = "flink",
        string bundle = "profile:live", int ageMinutes = 0)
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            INSERT INTO analytics.cplm_gate_results
                (loop_id, window_kind, window_start, window_end, sample_count, diagnosis, payload, source, bundle_hash, purpose, created_at)
            VALUES (@Loop, @kind, @start, @end, 100, @diagnosis, '{}'::jsonb, @source, @bundle, @purpose, NOW() - make_interval(mins => @ageMinutes))
            """, new { Loop, kind, start = end.AddHours(-4), end, diagnosis, source, bundle, purpose, ageMinutes });
    }

    private static long Ms(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();

    [Fact]
    public async Task Targets_include_only_missing_or_incomplete_rows()
    {
        await Seed("12h", M1, "NO_CALL");                                             // complete LIVE row: left alone
        await Seed("24h", M1, "NO_CALL", purpose: "REPLAY", source: "flink-replay");  // not the LIVE row: the window is missing
        await Seed("12h", M2, "NO_CALL", bundle: "profile:old", ageMinutes: 10);      // two bundles wrote the window:
        await Seed("12h", M2, "INSUFFICIENT_DATA", bundle: "profile:new");            //   the newest (incomplete) decides
        await Seed("24h", M2, "INSUFFICIENT_DATA");                                   // incomplete LIVE row: a target
        await Seed("4h", M1, "INSUFFICIENT_DATA");                                    // a kind the Fusion job never fuses: not read
        var store = new BackfillRecalcStore(_db, NullLogger<BackfillRecalcStore>.Instance);
        var kinds = BackfillRecalcPlanner.DefaultWindowKinds;

        var stored = await store.StoredWindowsAsync(new[] { Loop }, kinds, Ms(M1), Ms(M2), CancellationToken.None);
        var targets = BackfillRecalcPlanner.Targets(new[] { Loop }, Ms(M1), Ms(M2), Ms(M2.AddHours(2)), "FILL_GAPS", stored, kinds);

        stored.Should().HaveCount(3, "one row per LIVE window of the fused kinds: (12h, M1), (12h, M2), (24h, M2)");
        targets.Select(t => (t.WindowKind, t.WindowEndMs)).Should().BeEquivalentTo(new[]
        {
            ("24h", Ms(M1)), ("12h", Ms(M2)), ("24h", Ms(M2)),
        });
    }
}
