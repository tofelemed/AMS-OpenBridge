// CHG-375 (loop types Phase 6B round 2a): the health-effects read filtered by plant scope (site / area) and one effect, and the
// summary's LinkedLoops (the Overview device-health KPI's denominator), against the REAL traverse_cplm database (lab Postgres,
// TestDb). Probe rows use the prefix ZZHS<random> (loops, devices, a site / area / unit of their own) and are deleted at the end.
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

[Trait("Category", "Integration")]
[Collection("instrument-bindings-lab")]   // writes the shared lab registry: serialised with the other lab tests
public sealed class HealthEffectScopeDbTests : IAsyncLifetime
{
    private NpgsqlDataSource _db = null!;
    private readonly string _p = "ZZHS" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
    private string Site => "s" + _p.ToLowerInvariant();
    private string LoopA => "TIC" + _p;
    private string LoopB => "FIC" + _p;

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        await InstrumentHealthSchema.EnsureAsync(_db, default);
        await using var conn = await _db.OpenConnectionAsync();
        foreach (var (loop, area) in new[] { (LoopA, "area_a"), (LoopB, "area_b") })
            await conn.ExecuteAsync("""
                INSERT INTO cpm.loop_registry (loop_id, display_name, loop_type, site, area, unit, monitoring, is_active)
                VALUES (@loop, 'scope probe', 'FIC', @site, @area, @unit, '{"enabled":true}'::jsonb, TRUE)
                """, new { loop, site = Site, area, unit = "u_" + area + _p });
        await conn.ExecuteAsync("INSERT INTO cpm.instrument (tag_key, tag_name, created_by, updated_by) VALUES (@tag, @tag, 'tester', 'tester')",
            new { tag = "TT" + _p });
        await new InstrumentLinkStore(_db).CreateAsync(LoopA, new CreateLinkRequest("PV", "TT" + _p, null, DateTime.UtcNow.AddMinutes(-1), "TEST", false),
            "tester", default);
        var end = DateTime.UtcNow.AddHours(-1);
        foreach (var (loop, effect) in new[] { (LoopA, "WINDOW_EXCLUDED"), (LoopB, "MAINTENANCE") })
            await conn.ExecuteAsync("""
                INSERT INTO cpm.instrument_health_effect (loop_id, window_kind, window_start, window_end, health_mode, applied, changed, effects,
                                                          with_diagnosis, without_diagnosis, payload, emitted_at)
                VALUES (@loop, '12h', @start, @end, 'WATCH', FALSE, ARRAY['diagnosis'], ARRAY[@effect], 'A', 'B', '{}'::jsonb, NOW())
                """, new { loop, start = end.AddHours(-12), end, effect });
    }

    public async Task DisposeAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_health_effect WHERE loop_id LIKE '%' || @p", new { p = _p });
        await conn.ExecuteAsync("DELETE FROM cpm.loop_registry WHERE loop_id LIKE '%' || @p", new { p = _p });   // links cascade
        await conn.ExecuteAsync("DELETE FROM cpm.instrument WHERE tag_key LIKE '%' || @p", new { p = _p });
        await _db.DisposeAsync();
    }

    private Task<HealthEffectPage> Query(string? area = null, string? effect = null) =>
        HealthEffectSql.QueryAsync(_db, new HealthEffectQuery(null, null, null, null, null, 50, 0, Site, area, effect), default);

    [Fact]
    public async Task The_site_scope_counts_its_loops_and_its_linked_loops()
    {
        var page = await Query();
        page.Summary.Loops.Should().Be(2);
        page.Summary.LinkedLoops.Should().Be(1, "only the first probe loop has a device link in force");
        page.Items.Select(i => i.LoopId).Should().BeEquivalentTo(LoopA, LoopB);
    }

    [Fact]
    public async Task An_area_and_an_effect_narrow_the_rows_and_the_summary()
    {
        var area = await Query(area: "AREA_B");
        area.Items.Select(i => i.LoopId).Should().Equal(LoopB);
        area.Summary.LinkedLoops.Should().Be(0, "the second area has no device link");

        var effect = await Query(effect: "WINDOW_EXCLUDED");
        effect.Total.Should().Be(1);
        effect.Items.Single().LoopId.Should().Be(LoopA);
        effect.Summary.ByEffect.Should().Equal(new Dictionary<string, int> { ["WINDOW_EXCLUDED"] = 1 });
    }
}
