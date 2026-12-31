// CHG-456 - the review list (rankings?orderBy=priority) against the lab traverse_cplm (probe loops in their own site, removed
// afterwards): a finding without an open episode stays in it, an actively shelved one leaves it and is counted, and a finding
// is current for as long as it counts on the cards (60 minutes) - also in a last picture. The detected lists of the three
// finding cards equal their "+N detected".
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Traverse.CplmApi.Controllers;
using Traverse.CplmApi.Data;
using Traverse.CplmApi.Services.Kpi;
using Xunit;

namespace Traverse.CplmApi.Tests;

[Trait("Category", "Integration")]
[Collection("instrument-bindings-lab")]   // writes the shared lab registry: serialised with the other lab tests
public sealed class FleetReviewListTests : IAsyncLifetime
{
    private NpgsqlDataSource _db = null!;
    private readonly string _site = "rl_t_" + Guid.NewGuid().ToString("N")[..6];
    private string Loop(string n) => $"RLT_{_site[^6..].ToUpperInvariant()}_{n}";
    private string Mine => $"RLT_{_site[^6..].ToUpperInvariant()}_%";
    private static readonly DateTimeOffset Tick = new(DateTimeOffset.UtcNow.Ticks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        // RUN: running loops; OLD's newest result is 2 h old (the plant is running, so this is no last picture)
        await Add("run", "NOEVENT", 0.1, "DETECTED_OSCILLATION");
        await Add("run", "EVENT", 0.1, "SUSPECTED_OSCILLATION", episode: true);
        await Add("run", "SHELVED", 0.1, "CONFIRMED_FINAL_ELEMENT_NONLINEARITY", episode: true, shelvedForHours: 1);
        await Add("run", "LAPSED", 0.1, "DETECTED_FINAL_ELEMENT_NONLINEARITY", episode: true, shelvedForHours: -1);
        await Add("run", "OLD", 2, "SUSPECTED_EXCESSIVE_EFFORT", episode: true);
        // STOP: the plant stopped 13 h ago; one of its loops had already stopped 2 h before that
        await Add("stop", "S_OK", 13, "NO_CALL");
        await Add("stop", "S_NOEVENT", 13, "SUSPECTED_EXCESSIVE_EFFORT");
        await Add("stop", "S_DET", 13, "DETECTED_EXCESSIVE_EFFORT");
        await Add("stop", "S_OLD", 15, "CONFIRMED_OSCILLATION", episode: true);
    }

    private async Task Add(string unit, string n, double hoursAgo, string diagnosis, bool episode = false, double? shelvedForHours = null)
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            INSERT INTO cpm.loop_registry (loop_id, display_name, loop_type, site, area, unit, criticality, monitoring)
            VALUES (@loop, 'review list probe', 'FIC', @site, 'a', @unit, 'high', '{"enabled":true}'::jsonb)
            """, new { loop = Loop(n), site = _site, unit });
        await conn.ExecuteAsync("""
            INSERT INTO analytics.cplm_gate_results (loop_id, window_kind, window_end, diagnosis, severity, confidence, purpose, source, payload, created_at)
            VALUES (@loop, '12h', @end, @diagnosis, 'HIGH', 0.5, 'LIVE', 'flink', '{"auto_pct":1.0,"saturation_pct":0.0}'::jsonb, now())
            """, new { loop = Loop(n), end = Tick.AddHours(-hoursAgo), diagnosis });
        if (!episode) return;
        await conn.ExecuteAsync("""
            INSERT INTO analytics.cplm_event_frames (loop_id, window_kind, family, opened_at, peak_diagnosis, peak_confidence, shelf_state, shelve_until)
            VALUES (@loop, '12h', 'OSCILLATION', now() - interval '20 hours', @diagnosis, 0.5, @shelf, @until)
            """, new { loop = Loop(n), diagnosis, shelf = shelvedForHours is null ? "NONE" : "SHELVED",
                       until = shelvedForHours is { } h ? DateTimeOffset.UtcNow.AddHours(h) : (DateTimeOffset?)null });
    }

    public async Task DisposeAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM analytics.cplm_event_frames WHERE loop_id LIKE @p", new { p = Mine });
        await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_results WHERE loop_id LIKE @p", new { p = Mine });
        await conn.ExecuteAsync("DELETE FROM cpm.loop_registry WHERE site = @site", new { site = _site });
        await _db.DisposeAsync();
    }

    private static FleetReadCache Cache() => new(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
    private static IConfiguration Config(int? freshSeconds = null) => new ConfigurationBuilder().AddInMemoryCollection(
        freshSeconds is { } s ? new Dictionary<string, string?> { ["Cpm:Kpi:FreshSeconds"] = s.ToString() } : new()).Build();
    private static ControllerContext Ctx() => new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(((OkObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private async Task<JsonElement> List(string unit, string orderBy = "priority", int? freshSeconds = null) =>
        Json(await new CpmFleetController(_db, Cache(), Config(freshSeconds)) { ControllerContext = Ctx() }
            .GetRankings(site: _site, unit: unit, windowKind: "12h", orderBy: orderBy));

    private static IEnumerable<string?> Ids(JsonElement list) =>
        list.GetProperty("loops").EnumerateArray().Select(l => l.GetProperty("loopId").GetString());

    [Fact]
    public async Task A_finding_without_an_open_event_stays_in_the_list_and_a_shelved_one_is_counted_beside_it()
    {
        var run = await List("run");
        Ids(run).Should().BeEquivalentTo(new[] { Loop("NOEVENT"), Loop("EVENT"), Loop("LAPSED") });
        run.GetProperty("shelvedCount").GetInt32().Should().Be(1);
        run.GetProperty("loops").EnumerateArray().Single(l => l.GetProperty("loopId").GetString() == Loop("NOEVENT"))
            .GetProperty("episodeOpenedAt").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_finding_is_listed_for_as_long_as_the_cards_count_it()
    {
        (await List("run")).GetProperty("lastPicture").GetBoolean().Should().BeFalse();
        Ids(await List("run")).Should().NotContain(Loop("OLD"), "2 h old: the cards call it stale");
        Ids(await List("run", freshSeconds: 3 * 3600)).Should().Contain(Loop("OLD"), "one setting for both");
        Ids(await List("run", "confidence")).Should().Contain(Loop("OLD"), "the other rankings are unchanged");
    }

    [Fact]
    public async Task In_a_last_picture_the_list_holds_the_findings_of_that_picture()
    {
        var stop = await List("stop");
        stop.GetProperty("lastPicture").GetBoolean().Should().BeTrue();
        Ids(stop).Should().BeEquivalentTo(new[] { Loop("S_NOEVENT"), Loop("S_DET") }, "S_OLD was already 2 h old in that picture");
    }

    [Theory]
    [InlineData("run", 1, 1, 0)]
    [InlineData("stop", 0, 0, 1)]
    public async Task The_detected_count_of_a_card_is_the_length_of_its_list(string unit, int oscillating, int valve, int effort)
    {
        var api = new CpmFleetKpiController(_db, Cache(), Config(), PlantClock.Utc) { ControllerContext = Ctx() };
        var k = Json(await api.GetKpis(site: _site, unit: unit));
        foreach (var (key, count) in new[] { ("oscillating", oscillating), ("valve", valve), ("effort", effort) })
        {
            k.GetProperty("kpis").EnumerateArray().Single(f => f.GetProperty("key").GetString() == key)
                .GetProperty("detected").GetInt32().Should().Be(count, key);
            var list = Json(await api.GetKpiLoops(key + "-detected", site: _site, unit: unit));
            list.GetProperty("total").GetInt32().Should().Be(count, key);
            list.GetProperty("rowKey").GetString().Should().Be(key);
            list.GetProperty("figure").GetProperty("count").GetInt32().Should().Be(count, key);
            list.GetProperty("lastPicture").GetBoolean().Should().Be(unit == "stop");
        }
        // the trend of a detected list: each point is that day's list
        foreach (var p in Json(await api.GetTrend(days: 2, site: _site, unit: unit)).GetProperty("points").EnumerateArray())
            foreach (var key in new[] { "oscillating-detected", "valve-detected", "effort-detected" })
            {
                var asOf = p.GetProperty("isNow").GetBoolean() ? (DateTimeOffset?)null : p.GetProperty("asOf").GetDateTimeOffset();
                var list = Json(await api.GetKpiLoops(key, site: _site, unit: unit, asOf: asOf));
                p.GetProperty("kpis").EnumerateArray().Single(f => f.GetProperty("key").GetString() == key)
                    .GetProperty("count").GetInt32().Should().Be(list.GetProperty("total").GetInt32(), key);
            }
    }
}
