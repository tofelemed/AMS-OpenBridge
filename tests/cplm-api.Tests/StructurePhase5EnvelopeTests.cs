// CHG-358 (loop types Phase 5: ratio, split range, override, feedforward): a Phase 5 membership carries the structure's valid
// known settings as "settings", after "partners", only when it has some. A cascade membership and every loop without a Phase 5
// membership stay byte-identical. Pure, no database and no Kafka.
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class StructurePhase5EnvelopeTests
{
    private static readonly Guid Sid = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000001");
    private static readonly Guid Rid = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000003");
    private static readonly DateTime From = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);

    private static StructureEnvelope.Membership Cascade() =>
        new(Sid, "CASCADE", "SLAVE", "VALVE", From, new[] { new StructureEnvelope.Partner("TIC10403", "MASTER") });

    private static StructureEnvelope.Membership RatioSlave() =>
        new(Rid, "RATIO", "RATIO_SLAVE", null, From, new[] { new StructureEnvelope.Partner("FI1", "WILD_FLOW") });

    private static Dictionary<string, List<StructureEnvelope.Membership>> Of(params (string Loop, StructureEnvelope.Membership M)[] rows) =>
        rows.GroupBy(r => r.Loop).ToDictionary(g => g.Key, g => g.Select(r => r.M).ToList());

    [Fact]
    public void A_ratio_membership_carries_its_settings_after_partners_in_contract_order()
    {
        var m = StructureEnvelope.AttachSettings(Of(("FIC2", RatioSlave())),
            new Dictionary<Guid, (string, string?)> { [Rid] = ("RATIO", """{"ratioLowWildFlow":2.5,"ratio":1.5,"note":"x"}""") });
        StructureEnvelope.StructureJson("CAS", m["FIC2"]).Should().Be(
            """{"version":1,"normalMode":"CAS","memberships":[{"structureId":"6f1c2a5e-0000-4000-8000-000000000003","kind":"RATIO","role":"RATIO_SLAVE","outputDrives":null,"validFrom":"2026-12-18T00:00:00Z","partners":[{"loopId":"FI1","role":"WILD_FLOW"}],"settings":{"ratio":1.5,"ratioLowWildFlow":2.5}}]}""");
    }

    [Fact]
    public void Split_range_settings_are_numbers_and_the_selector_is_a_word()
    {
        StructureSettings.ForEnvelope("SPLIT_RANGE", """{"bOpenAt":100,"aClosedAt":50,"aOpenAt":0,"bClosedAt":50,"splitDeadBand":2}""")!
            .Should().Equal(new Dictionary<string, object> { ["aClosedAt"] = 50d, ["aOpenAt"] = 0d, ["bClosedAt"] = 50d, ["bOpenAt"] = 100d, ["splitDeadBand"] = 2d });
        var split = new StructureEnvelope.Membership(Rid, "SPLIT_RANGE", "MASTER", null, From, Array.Empty<StructureEnvelope.Partner>(),
            Settings: StructureSettings.ForEnvelope("SPLIT_RANGE", """{"aClosedAt":50,"aOpenAt":0}"""));
        StructureEnvelope.StructureJson(null, new[] { split }).Should().EndWith("\"partners\":[],\"settings\":{\"aClosedAt\":50,\"aOpenAt\":0}}]}");
        StructureSettings.ForEnvelope("OVERRIDE", """{"selector":"high"}""")!.Should().Equal(new Dictionary<string, object> { ["selector"] = "HIGH" });
    }

    [Fact]
    public void Without_known_valid_settings_the_key_is_not_sent()
    {
        StructureSettings.ForEnvelope("RATIO", "{}").Should().BeNull();
        StructureSettings.ForEnvelope("RATIO", """{"ratio":0,"other":3}""").Should().BeNull("an invalid stored value is never sent");
        StructureSettings.ForEnvelope("SPLIT_RANGE", """{"aClosedAt":40,"aOpenAt":40}""").Should().BeNull("a valve that closes where it opens has no split");
        StructureSettings.ForEnvelope("FEEDFORWARD", """{"ratio":2}""").Should().BeNull("a feedforward has no known settings");
        StructureSettings.ForEnvelope("RATIO", "not json").Should().BeNull();
        var m = StructureEnvelope.AttachSettings(Of(("FIC2", RatioSlave())), new Dictionary<Guid, (string, string?)> { [Rid] = ("RATIO", "{}") });
        StructureEnvelope.StructureJson(null, m["FIC2"]).Should().NotContain("settings");
    }

    [Fact]
    public void A_cascade_membership_stays_byte_identical_even_with_settings_stored()
    {
        var before = StructureEnvelope.StructureJson("cas", new[] { Cascade() });
        before.Should().Be(
            """{"version":1,"normalMode":"CAS","memberships":[{"structureId":"6f1c2a5e-0000-4000-8000-000000000001","kind":"CASCADE","role":"SLAVE","outputDrives":"VALVE","validFrom":"2026-12-18T00:00:00Z","partners":[{"loopId":"TIC10403","role":"MASTER"}]}]}""");
        StructureSettings.ForEnvelope("CASCADE", """{"ratio":2}""").Should().BeNull();
        var grouped = Of(("FIC1", Cascade()));
        var attached = StructureEnvelope.AttachSettings(grouped, new Dictionary<Guid, (string, string?)> { [Sid] = ("CASCADE", """{"ratio":2,"selector":"LOW"}""") });
        attached.Should().BeSameAs(grouped, "nothing to attach: the very same memberships");
        StructureEnvelope.StructureJson("cas", attached["FIC1"]).Should().Be(before);
        // a cascade membership never writes settings, even if one were set on it
        StructureEnvelope.StructureJson("cas", new[] { Cascade() with { Settings = new Dictionary<string, object> { ["ratio"] = 2d } } }).Should().Be(before);
    }

    [Fact]
    public void A_loop_in_a_cascade_and_a_split_range_gets_settings_on_the_split_range_only()
    {
        var split = new StructureEnvelope.Membership(Rid, "SPLIT_RANGE", "MASTER", "VALVE", From, Array.Empty<StructureEnvelope.Partner>());
        var m = StructureEnvelope.AttachSettings(Of(("TIC10102", Cascade()), ("TIC10102", split)), new Dictionary<Guid, (string, string?)>
        {
            [Sid] = ("CASCADE", "{}"),
            [Rid] = ("SPLIT_RANGE", """{"aClosedAt":50,"aOpenAt":0,"bClosedAt":50,"bOpenAt":100}"""),
        });
        m["TIC10102"][0].Settings.Should().BeNull();
        m["TIC10102"][1].Settings!.Keys.Should().Equal("aClosedAt", "aOpenAt", "bClosedAt", "bOpenAt");
    }

    [Fact]
    public void A_loop_in_no_structure_is_unchanged_and_the_query_reads_the_parameters()
    {
        StructureEnvelope.StructureJson(null, null).Should().Be("""{"version":1,"normalMode":null,"memberships":[]}""");
        StructureEnvelope.MembershipsSql.Should().Contain("s.parameters::text AS Parameters");
    }
}
