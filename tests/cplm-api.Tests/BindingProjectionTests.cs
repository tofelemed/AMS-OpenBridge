// CHG-305 (loop types H2, owner decision O-6): the cplm.loop.binding value built from the instrument links. Pure, no database.
// The field names are the contract the Flink side parses: any rename here must be matched there.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class BindingProjectionTests
{
    private static readonly DateTime D1 = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime D2 = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime D3 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static long Ms(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();

    private static ProjectionLink L(string loop, string role, string tag, string kind, DateTime from, DateTime? to = null, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), loop, role, tag, kind, from, to);

    private static JsonElement Value(string loop, string? unit, string mode, IReadOnlyList<HealthModeStep> history,
        IReadOnlyList<ProjectionLink> links, IReadOnlyList<ProjectionCascade> cascades, Dictionary<string, IReadOnlyList<ProjectionLink>> partnerLinks)
    {
        var bindings = BindingProjection.Bindings(loop, links, cascades, partnerLinks);
        return JsonDocument.Parse(BindingProjection.ValueJson(loop, unit, mode, history, bindings)).RootElement;
    }

    [Fact]
    public void Every_link_open_and_ended_is_sent_with_its_kind_and_the_exact_field_names()
    {
        var oldPv = L("FIC101", "PV", "FT101", LinkKinds.Primary, D1, D2);
        var newPv = L("FIC101", "PV", "FT101B", LinkKinds.Primary, D2);
        var vp = L("FIC101", "VP", "FV101", LinkKinds.ValvePositioner, D1);
        var v = Value("FIC101", "U100", HealthModeRules.Watch, new[] { new HealthModeStep("WATCH", 0) }, new[] { newPv, vp, oldPv },
            Array.Empty<ProjectionCascade>(), new());

        v.GetProperty("loop_id").GetString().Should().Be("FIC101");
        v.GetProperty("version").GetInt32().Should().Be(2);
        v.GetProperty("source").GetString().Should().Be("instrument_link");
        v.GetProperty("unit").GetString().Should().Be("U100");
        v.GetProperty("health_mode").GetString().Should().Be("WATCH");
        var b = v.GetProperty("bindings").EnumerateArray().ToList();
        b.Should().HaveCount(3);
        b.Select(x => x.GetProperty("device_id").GetString()).Should().Equal("FT101", "FT101B", "FV101");   // role, kind, from
        var first = b[0];
        first.EnumerateObject().Select(p => p.Name).Should().Equal("binding_id", "signal_role", "kind", "device_id", "installation_id",
            "source_id", "valid_from_ms", "valid_to_ms", "partner_loop_id", "variable_id");
        first.GetProperty("binding_id").GetString().Should().Be(oldPv.LinkId.ToString());
        first.GetProperty("signal_role").GetString().Should().Be("PV");
        first.GetProperty("kind").GetString().Should().Be("PRIMARY");
        first.GetProperty("source_id").GetString().Should().Be("prm");
        first.GetProperty("valid_from_ms").GetInt64().Should().Be(Ms(D1));
        first.GetProperty("valid_to_ms").GetInt64().Should().Be(Ms(D2), "an ended link keeps its history");
        first.GetProperty("installation_id").ValueKind.Should().Be(JsonValueKind.Null);
        first.GetProperty("partner_loop_id").ValueKind.Should().Be(JsonValueKind.Null);
        first.GetProperty("variable_id").ValueKind.Should().Be(JsonValueKind.Null);
        b[1].GetProperty("valid_to_ms").ValueKind.Should().Be(JsonValueKind.Null, "open");
        b[2].GetProperty("kind").GetString().Should().Be("VALVE_POSITIONER");
    }

    [Fact]
    public void A_loop_without_links_gets_an_empty_list_so_the_old_value_is_overwritten()
    {
        var v = Value("TIC9", null, HealthModeRules.Watch, Array.Empty<HealthModeStep>(), Array.Empty<ProjectionLink>(),
            Array.Empty<ProjectionCascade>(), new());
        v.GetProperty("bindings").GetArrayLength().Should().Be(0);
        v.GetProperty("unit").ValueKind.Should().Be(JsonValueKind.Null);
        v.GetProperty("health_mode_history").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public void Cascade_partners_become_dependencies_valid_only_while_the_link_and_the_structure_overlap()
    {
        var pvLink = L("TIC1", "PV", "TT1", LinkKinds.Primary, D1);                          // open since D1
        var opPos = L("TIC1", "OP", "TV1", LinkKinds.ValvePositioner, D1, D3);                // ended D3
        var spare = L("TIC1", "PV", "TT1B", LinkKinds.Redundant, D1);                          // not a dependency source
        var structure = new ProjectionCascade(Guid.NewGuid(), D2, null, new[] { "TIC1" });     // confirmed from D2
        var v = Value("FIC2", null, HealthModeRules.Enforce, new[] { new HealthModeStep("WATCH", 0), new HealthModeStep("ENFORCE", Ms(D3)) },
            Array.Empty<ProjectionLink>(), new[] { structure }, new() { ["TIC1"] = new[] { pvLink, opPos, spare } });

        var b = v.GetProperty("bindings").EnumerateArray().ToList();
        b.Should().HaveCount(2);
        var pv = b.Single(x => x.GetProperty("signal_role").GetString() == "PARTNER_PV");
        pv.GetProperty("kind").GetString().Should().Be("DEPENDENCY");
        pv.GetProperty("partner_loop_id").GetString().Should().Be("TIC1");
        pv.GetProperty("device_id").GetString().Should().Be("TT1");
        pv.GetProperty("binding_id").GetString().Should().Be($"{pvLink.LinkId}@FIC2");
        pv.GetProperty("valid_from_ms").GetInt64().Should().Be(Ms(D2), "the structure starts later than the link");
        pv.GetProperty("valid_to_ms").ValueKind.Should().Be(JsonValueKind.Null);
        var vp = b.Single(x => x.GetProperty("signal_role").GetString() == "PARTNER_VP");
        vp.GetProperty("device_id").GetString().Should().Be("TV1");
        vp.GetProperty("valid_from_ms").GetInt64().Should().Be(Ms(D2));
        vp.GetProperty("valid_to_ms").GetInt64().Should().Be(Ms(D3), "the link ended before the structure");
        v.GetProperty("health_mode").GetString().Should().Be("ENFORCE");
        var h = v.GetProperty("health_mode_history").EnumerateArray().ToList();
        h.Select(x => x.GetProperty("mode").GetString()).Should().Equal("WATCH", "ENFORCE");
        h[1].GetProperty("from_ms").GetInt64().Should().Be(Ms(D3));
    }

    [Fact]
    public void A_retired_structure_clips_the_dependency_and_a_link_outside_it_is_dropped()
    {
        var before = L("FIC3", "PV", "FT3", LinkKinds.Primary, D1, D2);   // ended before the structure began
        var during = L("FIC3", "PV", "FT3B", LinkKinds.Primary, D2);
        var vpPrimary = L("FIC3", "VP", "FV3", LinkKinds.Primary, D1);    // no positioner: a PRIMARY on VP is used
        var retired = new ProjectionCascade(Guid.NewGuid(), D2, D3, new[] { "FIC3", "TIC4" });
        var bindings = BindingProjection.Bindings("TIC4", Array.Empty<ProjectionLink>(), new[] { retired },
            new Dictionary<string, IReadOnlyList<ProjectionLink>> { ["FIC3"] = new[] { before, during, vpPrimary } });

        bindings.Should().HaveCount(2, "the loop itself is not its own partner and the old link never overlapped");
        bindings.Single(x => x.SignalRole == BindingProjection.PartnerPv).Should()
            .Match<ProjectionBinding>(x => x.DeviceId == "FT3B" && x.ValidFrom == D2 && x.ValidTo == D3 && x.PartnerLoopId == "FIC3");
        bindings.Single(x => x.SignalRole == BindingProjection.PartnerVp).DeviceId.Should().Be("FV3");
    }

    [Fact]
    public void A_positioner_wins_over_a_primary_on_vp_and_two_structures_with_one_partner_keep_unique_ids()
    {
        var pos = L("FIC5", "VP", "FV5", LinkKinds.ValvePositioner, D1);
        var vpPrimary = L("FIC5", "VP", "ZT5", LinkKinds.Primary, D1);
        var s1 = new ProjectionCascade(Guid.NewGuid(), D1, D2, new[] { "FIC5" });
        var s2 = new ProjectionCascade(Guid.NewGuid(), D3, null, new[] { "FIC5" });
        var bindings = BindingProjection.Bindings("TIC6", Array.Empty<ProjectionLink>(), new[] { s2, s1 },
            new Dictionary<string, IReadOnlyList<ProjectionLink>> { ["FIC5"] = new[] { pos, vpPrimary } });

        bindings.Should().HaveCount(2).And.OnlyContain(b => b.DeviceId == "FV5" && b.SignalRole == BindingProjection.PartnerVp);
        bindings.Select(b => b.BindingId).Should().OnlyHaveUniqueItems().And.Contain($"{pos.LinkId}@TIC6");
        bindings[0].ValidFrom.Should().Be(D1);
        bindings[1].ValidFrom.Should().Be(D3);
    }

    [Fact]
    public void The_envelope_and_key_match_the_old_publisher()
    {
        var env = JsonDocument.Parse(BindingProjection.Envelope("FIC101", "{\"loop_id\":\"FIC101\"}")).RootElement;
        env.GetProperty("calcInstanceId").GetString().Should().Be("FIC101");
        var p = env.GetProperty("parameters").EnumerateArray().Single();
        p.GetProperty("name").GetString().Should().Be("cplm.loop.binding");
        p.GetProperty("value").GetString().Should().Be("{\"loop_id\":\"FIC101\"}", "the value is a JSON string, as before");
        BindingProjection.Key("FIC101").Should().Be("FIC101|binding");
    }
}
