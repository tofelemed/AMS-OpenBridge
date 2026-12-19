// CHG-429 (SME review R02 H4 / 12.4): the masked short read against a real schema (a fresh database built from
// migration/schema like the other PlainCplmDb fixtures). A loop with an INELIGIBLE PV interval loses exactly the windows
// that overlap it; a loop without health rows reads byte-identical to KpiSql.Short. Needs the lab Postgres server.
using Dapper;
using FluentAssertions;
using Traverse.CplmApi.Data;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class PvMaskCplmDb : PlainCplmDb
{
    public PvMaskCplmDb() : base("cplm_pv_mask_test") { }
}

[Trait("Category", "Integration")]
public sealed class PvHealthMaskDbTests : IClassFixture<PvMaskCplmDb>, IAsyncLifetime
{
    private const string Masked = "PVMASK-A";
    private const string Plain = "PVMASK-B";
    private readonly PvMaskCplmDb _fx;
    // two hours ago, on the minute: inside today's / yesterday's partitions
    private static readonly DateTime T = OnTheMinute(DateTime.UtcNow).AddHours(-2);

    private static DateTime OnTheMinute(DateTime now) => new(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

    public PvHealthMaskDbTests(PvMaskCplmDb fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        await using var conn = await _fx.Db.OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM analytics.cplm_short_feature_results; DELETE FROM cpm.loop_health_context;");
        foreach (var loop in new[] { Masked, Plain })
            for (var k = 1; k <= 12; k++)   // 5m windows ending T+5 … T+60
                await conn.ExecuteAsync("""
                    INSERT INTO analytics.cplm_short_feature_results (loop_id, window_kind, window_start, window_end, sample_count, mae, payload, source)
                    VALUES (@loop, '5m', @start, @end, 60, @mae, '{"sufficient_data":true}'::jsonb, 'flink')
                    """, new { loop, start = T.AddMinutes(5 * k - 5), end = T.AddMinutes(5 * k), mae = k * 0.1 });
        // the masked loop's PV lane: usable, F from T+20 to T+30, usable again; plus rows the mask must ignore
        foreach (var (role, from, to, elig, mode) in new (string, int, int?, string, string?)[]
        {
            ("PV", -1440, 20, "ELIGIBLE", "ENFORCE"),
            ("PV", 20, 30, "INELIGIBLE", "WATCH"),       // WATCH excludes an unusable PV too (R02 12.3)
            ("PV", 30, null, "ELIGIBLE", "ENFORCE"),
            ("OP", 40, 50, "INELIGIBLE", "ENFORCE"),     // not the PV
            ("PV", 50, 55, "INELIGIBLE", null),           // a pre-H2 record: not a timeline interval
        })
            await conn.ExecuteAsync("""
                INSERT INTO cpm.loop_health_context (loop_id, signal_role, device_id, from_at, to_at, eligibility,
                                                     descriptive_eligibility, health_mode)
                VALUES (@loop, @role, 'FT-1', @from, @to, @elig, @elig, @mode)
                """, new { loop = Masked, role, from = T.AddMinutes(from), to = to is int t ? T.AddMinutes(t) : (DateTime?)null, elig, mode });
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string Rows(IEnumerable<dynamic> rows) =>
        string.Join("\n", rows.Select(r => string.Join("|", ((IDictionary<string, object?>)r).OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"))));

    [Fact]
    public async Task The_lane_gives_the_one_unusable_pv_interval()
    {
        await using var conn = await _fx.Db.OpenConnectionAsync();
        var spans = await PvHealthMask.LoadAsync(conn, Masked.ToLowerInvariant(), null, null, floorAtStoredRows: true);
        spans.Should().Equal(new PvMaskSpan(T.AddMinutes(20), T.AddMinutes(30), PvHealthMask.Invalid));
        (await PvHealthMask.LoadAsync(conn, Plain, null, null, floorAtStoredRows: true)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_masked_loop_loses_exactly_the_overlapping_windows()
    {
        await using var conn = await _fx.Db.OpenConnectionAsync();
        var batch = await KpiReads.LatestByResolutionAsync(conn, Masked, new[] { ("5m", false) }, 100);
        var ends = batch["5m"].Samples.Select(r => (DateTime)((IDictionary<string, object?>)r)["window_end"]!).ToList();
        ends.Should().HaveCount(10);
        ends.Should().NotContain(new[] { T.AddMinutes(25), T.AddMinutes(30) }, "[20,25) and [25,30) overlap the F interval [20,30)");
        ends.Should().Contain(new[] { T.AddMinutes(20), T.AddMinutes(35) }, "windows touching the interval's edges keep their values");
    }

    [Fact]
    public async Task A_page_stays_full_and_a_bounded_read_masks_the_same_windows()
    {
        await using var conn = await _fx.Db.OpenConnectionAsync();
        var from = new DateTimeOffset(T.AddMinutes(15));
        var to = new DateTimeOffset(T.AddMinutes(45));
        var (lo, hi) = KpiReads.MaskRange("5m", from, to, null);
        var spans = await PvHealthMask.LoadAsync(conn, Masked, lo, hi, floorAtStoredRows: false);
        var (sql, param) = KpiReads.ShortQuery(spans, Masked, "5m", from, to, null, 3);
        var rows = (await conn.QueryAsync(sql, param)).ToList();
        rows.Select(r => (DateTime)((IDictionary<string, object?>)r)["window_end"]!)
            .Should().Equal(T.AddMinutes(45), T.AddMinutes(40), T.AddMinutes(35));
        var (sql2, param2) = KpiReads.ShortQuery(spans, Masked, "5m", from, to, new DateTimeOffset(T.AddMinutes(35)), 3);
        (await conn.QueryAsync(sql2, param2)).Select(r => (DateTime)((IDictionary<string, object?>)r)["window_end"]!)
            .Should().Equal(new[] { T.AddMinutes(20), T.AddMinutes(15) }, "the next page skips the masked windows");
    }

    [Fact]
    public async Task A_loop_without_health_rows_reads_byte_identical()
    {
        await using var conn = await _fx.Db.OpenConnectionAsync();
        var batch = await KpiReads.LatestByResolutionAsync(conn, Plain, new[] { ("5m", false) }, 100);
        var single = await conn.QueryAsync(KpiSql.Short,
            new { loopId = Plain, resolution = "5m", from = (DateTimeOffset?)null, to = (DateTimeOffset?)null, limit = 100, before = (DateTimeOffset?)null });
        Rows(batch["5m"].Samples).Should().Be(Rows(single));
        batch["5m"].Count.Should().Be(12);
    }
}
