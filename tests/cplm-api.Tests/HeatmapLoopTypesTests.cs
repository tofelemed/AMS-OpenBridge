// CHG-377 (loop types Phase 6B round 2a, Performance): the fleet heatmap row carries a cascade member's compact cascade copy, the
// loop's declared normal mode and its time in that mode - and nothing new for any other loop (the parity rule). Pure tests for
// the helper and the SQL text; one Integration test runs the heatmap SQL on the lab database (CPLM_TEST_DB, port 5436).
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.Data;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class HeatmapLoopTypesTests
{
    private const string Cascade = """
        {"role":"SLAVE","structure_id":"3f1613b1-848b-41f0-aea4-849e6369d85c","partner_loop_id":"LT_TIC10101",
         "dominant_state":"CLOSED","state_shares":{"CLOSED":0.83,"OPEN":0.06,"UNKNOWN":0.11},"problem_exists":true,
         "cause":"SLAVE_VALVE","cause_loop_id":"LT_FIC10102","counted_on_loop_id":"LT_FIC10102","own_exclusion":null,
         "own_diagnosis":"SUSPECTED_OSCILLATION",
         "link_state":"OK","samples":419}
        """;

    [Fact]
    public void A_cascade_object_becomes_the_compact_copy()
    {
        var c = HeatmapLoopTypes.Cascade(Cascade)!;
        c["role"].Should().Be("SLAVE");
        c["partner_loop_id"].Should().Be("LT_TIC10101");
        c["closed_share"].Should().Be(0.83);
        c["counted_on_loop_id"].Should().Be("LT_FIC10102");
        c["problem_exists"].Should().Be(true);
        c["own_diagnosis"].Should().Be("SUSPECTED_OSCILLATION");
        c.Should().NotContainKey("link_state").And.NotContainKey("samples").And.NotContainKey("state_shares");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[1,2]")]
    [InlineData("{not json")]
    public void No_cascade_is_null(string? json) => HeatmapLoopTypes.Cascade(json).Should().BeNull();

    [Fact]
    public void Normal_mode_and_share_are_null_when_absent()
    {
        HeatmapLoopTypes.Mode(null).Should().BeNull();
        HeatmapLoopTypes.Mode(" ").Should().BeNull();
        HeatmapLoopTypes.Mode("cas").Should().Be("CAS");
        HeatmapLoopTypes.Pct(null).Should().BeNull();
        HeatmapLoopTypes.Pct(double.NaN).Should().BeNull();
        HeatmapLoopTypes.Pct(0.97).Should().Be(0.97);
    }

    [Fact]
    public void A_standalone_row_serialises_without_the_new_keys()
    {
        var row = new
        {
            loopId = "FIC-1",
            cascade = HeatmapLoopTypes.Cascade(null),
            normalMode = HeatmapLoopTypes.Mode(null),
            normalModePct = HeatmapLoopTypes.Pct(null),
        };
        var json = JsonSerializer.Serialize(row, new JsonSerializerOptions
        { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        json.Should().Be("{\"loopId\":\"FIC-1\"}");
    }

    [Fact]
    public void The_sql_reads_the_new_fields_from_rows_it_already_reads()
    {
        var sql = FleetLatestSql.HeatmapFiltered("");
        sql.Should().Contain("r.normal_mode AS declared_normal_mode");
        sql.Should().Contain("((g.payload->'cascade') - 'state_segments')::text AS cascade", "the newest window's lateral");
        sql.Should().Contain("((vp.payload->'cascade') - 'state_segments')::text AS v_cascade", "the last stored verdict's lookup");
        // the verdict probe still carries no payload (CHG-226 follow-up)
        var end = sql.IndexOf(") v ON TRUE", StringComparison.Ordinal);
        var start = sql.LastIndexOf("LEFT JOIN LATERAL (", end, StringComparison.Ordinal);
        sql[start..end].Should().NotContain("payload");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task The_heatmap_sql_runs_on_the_lab_database()
    {
        await using var db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        await using var conn = await db.OpenConnectionAsync();
        var rows = (await conn.QueryAsync(FleetLatestSql.HeatmapFiltered(""),
            new { site = (string?)null, area = (string?)null, unit = (string?)null, windowKind = "12h", limit = 2000 })).ToList();
        rows.Should().NotBeEmpty();
        var first = (IDictionary<string, object>)rows[0];
        first.Should().ContainKeys("declared_normal_mode", "cascade", "normal_mode_pct", "v_cascade", "v_normal_mode_pct");
        foreach (IDictionary<string, object> r in rows)
            if (r["cascade"] is string c) HeatmapLoopTypes.Cascade(c).Should().NotBeNull();
    }
}
