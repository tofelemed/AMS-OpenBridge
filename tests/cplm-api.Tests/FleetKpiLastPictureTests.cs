// CHG-455 - the endpoints when data stops, against the lab traverse_cplm (probe loops in their own site, removed afterwards):
// the performance figures, their lists, today's trend point and the review list come from ONE last complete picture; the three
// cards that say data has stopped stay as of now; count = list for every key.
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Traverse.CplmApi.Controllers;
using Traverse.CplmApi.Data;
using Traverse.CplmApi.Services.Kpi;
using Xunit;

namespace Traverse.CplmApi.Tests;

[Trait("Category", "Integration")]
[Collection("instrument-bindings-lab")]   // writes the shared lab registry: serialised with the other lab tests
public sealed class FleetKpiLastPictureTests : IAsyncLifetime
{
    private NpgsqlDataSource _db = null!;
    private readonly string _site = "lp_t_" + Guid.NewGuid().ToString("N")[..6];
    private string Loop(string n) => $"LPT_{_site[^6..].ToUpperInvariant()}_{n}";
    // the engine's window ends are aligned, so every loop of one tick has the same end
    private static readonly DateTimeOffset Tick = new(DateTimeOffset.UtcNow.Ticks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero);

    private const string Good = """{"auto_pct":1.0,"manual_pct":0.0,"saturation_pct":0.0,"gates":{"G3":"PASS","G4":"PASS"}}""";
    private const string Osc = """{"auto_pct":0.99,"manual_pct":0.0,"saturation_pct":0.3}""";
    private const string Man = """{"auto_pct":0.1,"manual_pct":0.9,"saturation_pct":0.0}""";
    private const string Gap = """{"completeness":0.4,"gate0_reason":"INCOMPLETE"}""";

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        // STOP: everything stopped 13 h ago; one loop was already unjudged, one is new
        await Three("stop", hoursAgo: 13);
        await Add("stop", "GAP", 13, "INSUFFICIENT_DATA", Gap);
        await Add("stop", "NEW", null, null, null);
        // BACK: the same stop, but data is back since a while: every newest window is still incomplete
        await Three("back", hoursAgo: 5, newestIncomplete: true);
        // RUN: seven loops running
        for (var i = 0; i < 7; i++) await Add("run", $"R{i}", 0.1, "NO_CALL", Good);
        // the findings' open episodes (missing data never closes an episode)
        await using var conn = await _db.OpenConnectionAsync();
        foreach (var n in new[] { "S_OSC", "B_OSC" })
            await conn.ExecuteAsync("""
                INSERT INTO analytics.cplm_event_frames (loop_id, window_kind, family, opened_at, peak_diagnosis, peak_confidence)
                VALUES (@loop, '12h', 'OSCILLATION', now() - interval '20 hours', 'CONFIRMED_OSCILLATION', 0.9)
                """, new { loop = Loop(n) });
    }

    private async Task Three(string unit, double hoursAgo, bool newestIncomplete = false)
    {
        var u = unit[..1].ToUpperInvariant();
        foreach (var (n, d, p) in new[] { ("OK", "NO_CALL", Good), ("OSC", "CONFIRMED_OSCILLATION", Osc), ("MAN", "EXCLUDED_MODE", Man) })
        {
            await Add(unit, $"{u}_{n}", hoursAgo, d, p);
            if (newestIncomplete) await Row($"{u}_{n}", 0.1, "INSUFFICIENT_DATA", Gap);
        }
    }

    private async Task Add(string unit, string n, double? hoursAgo, string? diagnosis, string? payload)
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            INSERT INTO cpm.loop_registry (loop_id, display_name, loop_type, site, area, unit, criticality, monitoring)
            VALUES (@loop, 'last picture probe', 'FIC', @site, 'a', @unit, 'high', '{"enabled":true}'::jsonb)
            """, new { loop = Loop(n), site = _site, unit });
        if (hoursAgo is { } h) await Row(n, h, diagnosis!, payload!);
    }

    private async Task Row(string n, double hoursAgo, string diagnosis, string payload)
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            INSERT INTO analytics.cplm_gate_results (loop_id, window_kind, window_end, diagnosis, severity, confidence, purpose, source, payload, created_at)
            VALUES (@loop, '12h', @end, @diagnosis, 'HIGH', 0.9, 'LIVE', 'flink', @payload::jsonb, now())
            """, new { loop = Loop(n), end = Tick.AddHours(-hoursAgo), diagnosis, payload });
    }

    public async Task DisposeAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM analytics.cplm_event_frames WHERE loop_id LIKE @p", new { p = $"LPT_{_site[^6..].ToUpperInvariant()}_%" });
        await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_results WHERE loop_id LIKE @p", new { p = $"LPT_{_site[^6..].ToUpperInvariant()}_%" });
        await conn.ExecuteAsync("DELETE FROM cpm.loop_registry WHERE site = @site", new { site = _site });
        await _db.DisposeAsync();
    }

    private static FleetReadCache Cache() => new(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
    private static Microsoft.Extensions.Configuration.IConfiguration Config() => new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
    private static ControllerContext Ctx() => new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
    private CpmFleetKpiController Kpis() => new(_db, Cache(), Config(), PlantClock.Utc) { ControllerContext = Ctx() };
    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(((OkObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static int Count(JsonElement k, string key) =>
        k.GetProperty("kpis").EnumerateArray().Single(f => f.GetProperty("key").GetString() == key).GetProperty("count").GetInt32();
    private static (bool Last, DateTimeOffset? At) Picture(JsonElement e) => (e.GetProperty("lastPicture").GetBoolean(),
        e.GetProperty("pictureAt").ValueKind == JsonValueKind.Null ? null : e.GetProperty("pictureAt").GetDateTimeOffset());

    [Fact]
    public async Task After_a_stop_the_performance_cards_keep_the_last_picture_and_the_coverage_cards_say_it_stopped()
    {
        var k = Json(await Kpis().GetKpis(site: _site, unit: "stop"));
        Picture(k).Should().Be((true, Tick.AddHours(-13)));
        k.GetProperty("monitored").GetInt32().Should().Be(5);
        foreach (var (key, count) in new[] { ("acceptable", 1), ("oscillating", 1), ("normal-mode", 2), ("manual-mode", 1), ("saturated", 1) })
            Count(k, key).Should().Be(count, $"{key} is the picture of 13 h ago");
        foreach (var (key, count) in new[] { ("not-assessable", 0), ("stale", 4), ("never-evaluated", 1) })
            Count(k, key).Should().Be(count, $"{key} is as of now");
        k.GetProperty("states").GetProperty("stale").GetInt32().Should().Be(4);
        k.GetProperty("performance").GetProperty("assessed").GetInt32().Should().Be(2, "the headline is the same picture");
        k.GetProperty("newestResultAt").GetDateTimeOffset().Should().Be(Tick.AddHours(-13), "Pipeline Health keeps the true age");
        k.TryGetProperty("previous", out _).Should().BeFalse("no screen shows the picture of 24 h earlier any more: one classification less");
    }

    [Fact]
    public async Task Data_back_with_incomplete_windows_keeps_the_last_picture_too()
    {
        var k = Json(await Kpis().GetKpis(site: _site, unit: "back"));
        Picture(k).Should().Be((true, Tick.AddHours(-5)));
        (Count(k, "acceptable"), Count(k, "oscillating"), Count(k, "manual-mode")).Should().Be((1, 1, 1));
        (Count(k, "not-assessable"), Count(k, "stale")).Should().Be((3, 0), "the loops deliver again, but cannot be judged yet");
        k.GetProperty("notAssessableByReason")[0].GetProperty("reason").GetString().Should().Be("INCOMPLETE_DATA");
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("back")]
    [InlineData("run")]
    [InlineData(null)]
    public async Task Every_figure_equals_its_list_and_todays_trend_point_is_the_cards(string? unit)
    {
        var api = Kpis();
        var k = Json(await api.GetKpis(site: _site, unit: unit));
        foreach (var f in k.GetProperty("kpis").EnumerateArray().Concat(k.GetProperty("segments").EnumerateArray()))
        {
            var key = f.GetProperty("key").GetString()!;
            var list = Json(await api.GetKpiLoops(key, site: _site, unit: unit, pageSize: 200));
            list.GetProperty("total").GetInt32().Should().Be(f.GetProperty("count").GetInt32(), key);
            list.GetProperty("figure").GetProperty("count").GetInt32().Should().Be(f.GetProperty("count").GetInt32(), key);
            Picture(list).Last.Should().Be(!FleetKpiPicture.AlwaysNow(key) && Picture(k).Last, key);
        }
        k.GetProperty("segments").EnumerateArray().Sum(s => s.GetProperty("count").GetInt32()).Should()
            .Be(k.GetProperty("monitored").GetInt32(), "the bar is one partition, all of it from one picture");
        var today = Json(await api.GetTrend(days: 2, site: _site, unit: unit)).GetProperty("points").EnumerateArray().Last();
        foreach (var f in today.GetProperty("kpis").EnumerateArray())
        {
            // CHG-456: the detected lists have a trend too; their count stands on the card they belong to
            var key = f.GetProperty("key").GetString()!;
            var card = FleetKpiDetected.CardOf(key);
            var shown = card is null ? Count(k, key) : k.GetProperty("kpis").EnumerateArray()
                .Single(x => x.GetProperty("key").GetString() == card).GetProperty("detected").GetInt32();
            f.GetProperty("count").GetInt32().Should().Be(shown, "today's bar is the card");
        }
    }

    [Fact]
    public async Task A_row_of_the_last_picture_carries_its_true_age()
    {
        var row = Json(await Kpis().GetKpiLoops("oscillating", site: _site, unit: "stop")).GetProperty("rows")[0];
        row.GetProperty("windowEnd").GetDateTimeOffset().Should().Be(Tick.AddHours(-13));
        row.GetProperty("ageSeconds").GetDouble().Should().BeInRange(13 * 3600 - 5, 13 * 3600 + 300);
        row.GetProperty("state").GetString().Should().Be("Assessed", "as it was judged in that picture");
    }

    [Fact]
    public async Task One_unit_stopping_leaves_the_plant_at_the_present()
    {
        var plant = Json(await Kpis().GetKpis(site: _site));
        Picture(plant).Should().Be((false, Tick.AddHours(-0.1)), "7 of 13 delivering loops are current");
        Count(plant, "acceptable").Should().Be(7);
        Count(plant, "stale").Should().Be(4);
        Picture(Json(await Kpis().GetKpis(site: _site, unit: "run"))).Last.Should().BeFalse();
    }

    [Fact]
    public async Task Without_any_result_there_is_no_picture_time()
    {
        var k = Json(await Kpis().GetKpis(site: _site, windowKind: "24h"));
        Picture(k).Should().Be((false, null));
        Count(k, "never-evaluated").Should().Be(15);
    }

    [Fact]
    public async Task The_review_list_is_the_one_of_the_same_picture()
    {
        var api = new CpmFleetController(_db, Cache(), Config()) { ControllerContext = Ctx() };
        async Task<JsonElement> List(string unit, string orderBy = "priority") =>
            Json(await api.GetRankings(site: _site, unit: unit, windowKind: "12h", orderBy: orderBy));

        var stop = await List("stop");
        Picture(stop).Should().Be((true, Tick.AddHours(-13)));
        stop.GetProperty("loops").EnumerateArray().Select(l => l.GetProperty("loopId").GetString()).Should()
            .Equal(new[] { Loop("S_OSC") }, "13 h old, and the finding of the picture the cards show");
        var row = stop.GetProperty("loops")[0];
        row.GetProperty("windowEnd").GetDateTime().ToUniversalTime().Should().Be(Tick.AddHours(-13).UtcDateTime);
        row.GetProperty("priority").GetString().Should().Be("HIGH");
        stop.GetProperty("shelvedCount").GetInt32().Should().Be(0);

        Picture(await List("back")).Should().Be((true, Tick.AddHours(-5)));
        var run = await List("run");
        Picture(run).Should().Be((false, Tick.AddHours(-0.1)));
        run.GetProperty("loops").GetArrayLength().Should().Be(0);
        (await List("stop", "confidence")).TryGetProperty("lastPicture", out _).Should().BeFalse("the other rankings are unchanged");
    }
}
