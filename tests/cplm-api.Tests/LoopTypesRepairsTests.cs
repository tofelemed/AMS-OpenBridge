// Loop types Phase 1 repairs (design section 5) that need no database: B1 (one path per role on read and on write), B3 (a
// loop that drives another loop's set point has no valve position to miss), B8 (the priority queue reads the shelf where
// CHG-032 keeps it), B9 (G10 reaches the KPI history). The B8 behaviour against the lab database is in FleetPrioritySqlTests.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Data;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Registry;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class LoopTypesRepairsTests
{
    // ── B1 ──

    [Fact]
    public void Two_rows_of_one_role_read_as_one_path_instead_of_failing_the_list()
    {
        var tags = CpmLoopRegistryReads.TagsByRole(new[] { ("PV", "site/u/fic1.pv_b"), ("pv", "site/u/fic1.pv_a"), ("OP", "site/u/fic1.op") });
        tags.Should().BeEquivalentTo(new Dictionary<string, string> { ["PV"] = "site/u/fic1.pv_a", ["OP"] = "site/u/fic1.op" });
    }

    [Fact]
    public void A_request_with_one_role_twice_is_refused_in_plain_words()
    {
        FluentActions.Invoking(() => RegistryEditMerge.EnsureOnePathPerRole(new[] { new CpmTagMapEntry("PV", "a/b/x.pv"), new CpmTagMapEntry("pv", "a/b/y.pv") }))
            .Should().Throw<ArgumentException>().WithMessage("Each signal role takes one path; given more than once: PV");
        FluentActions.Invoking(() => RegistryEditMerge.EnsureOnePathPerRole(new[] { new CpmTagMapEntry("PV", "a/b/x.pv"), new CpmTagMapEntry("STATUS", "a/b/x.st") }))
            .Should().NotThrow();
        FluentActions.Invoking(() => RegistryEditMerge.EnsureOnePathPerRole(null)).Should().NotThrow();
    }

    // ── B3 ──

    private static JsonElement Eng(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void A_loop_that_drives_another_loops_set_point_has_no_valve_position_to_miss()
    {
        OptionalInputs.VpApplicability(Eng("{}"), "OP_TO_SLAVE_SP").Should().Be(InputApplicability.NotApplicable);
        OptionalInputs.VpApplicability((string?)null, "op_to_slave_sp").Should().Be(InputApplicability.NotApplicable);
        OptionalInputs.VpApplicability(Eng("""{"vpApplicability":"EXPECTED"}"""), "OP_TO_SLAVE_SP").Should().Be(InputApplicability.Expected, "the engineer's word still wins");
        OptionalInputs.VpApplicability("not_installed", "OP_TO_VALVE").Should().Be(InputApplicability.NotInstalled);
        OptionalInputs.VpApplicability("rubbish", "OP_TO_VALVE").Should().Be(InputApplicability.Expected);
        OptionalInputs.VpApplicabilitySql.Should().Contain("'OP_TO_SLAVE_SP'", "the fleet counts use the same rule");
        JsonDocument.Parse(CpmLoopRegistryService.EngineeringParameter("{}", "OP_TO_SLAVE_SP")["value"]).RootElement
            .GetProperty("vpApplicability").GetString().Should().Be("NOT_APPLICABLE");
    }

    [Fact]
    public void Every_no_valve_path_is_in_the_sql_copy_too()
    {
        foreach (var path in OptionalInputs.NoValveCommandPaths)
            OptionalInputs.VpApplicabilitySql.Should().Contain($"'{path}'");
    }

    // ── B8 ──

    [Fact]
    public void The_priority_queue_reads_the_shelf_where_shelving_writes_it()
    {
        FleetPrioritySql.Queue().Should().Contain("e.shelf_state = 'SHELVED'").And.Contain("NOT ((e.shelf_state");
        FleetPrioritySql.ShelvedCount().Should().Contain("e.shelf_state = 'SHELVED'").And.Contain("e.shelve_until > now()");
    }

    // ── B9 ──

    private static readonly IotDbWriteOptions V2 = new()
        { LoopRootPrefix = "root.hdpe.cpm", Layout = "v2", KpiDatabase = "root.hdpe.kpi", ShortKpiDatabase = "root.hdpe.kpis" };

    [Theory]
    [InlineData(KpiResultKind.Gate, "12h")]
    [InlineData(KpiResultKind.Gate, "24h")]
    [InlineData(KpiResultKind.Long, "24h")]
    public void G10_reaches_the_kpi_history_under_the_name_the_engine_publishes(KpiResultKind kind, string window)
    {
        var json = $$"""
            {"loop_id":"FIC1","window_kind":"{{window}}","windowEndMs":1793709000000,"purpose":"LIVE","sample_count":10,
             "gate9_status":"PASS","gate10_valve_output":"WARN","gate11_status":"PASS"}
            """;
        var p = KpiHistoryMapper.Map(kind, JsonDocument.Parse(json).RootElement, V2, out var why);
        why.Should().BeNull();
        p!.Fields.Should().Contain(new KeyValuePair<string, object?>("g10", "WARN"));
        p.Fields.Should().Contain(new KeyValuePair<string, object?>("g9", "PASS"));
    }

    [Fact]
    public void A_gate10_status_field_still_wins_when_present()
    {
        var json = """{"loop_id":"FIC1","window_kind":"24h","windowEndMs":1793709000000,"gate10_status":"PASS","gate10_valve_output":"WARN"}""";
        KpiHistoryMapper.Map(KpiResultKind.Gate, JsonDocument.Parse(json).RootElement, V2, out _)!
            .Fields.Should().Contain(new KeyValuePair<string, object?>("g10", "PASS"));
    }
}
