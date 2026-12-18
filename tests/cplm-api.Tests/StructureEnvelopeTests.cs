// Loop types Phase 1 (design section 3): what the per-loop metadata envelope carries. cplm.loop.evidence keeps peers exactly
// as before and adds typed links (repair B2); cplm.loop.structure is sent for every loop, an explicit empty value when the
// loop is in no active confirmed structure. Pure, no database and no Kafka.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class StructureEnvelopeTests
{
    private static readonly Guid Sid = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000001");
    private static readonly DateTime From = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);

    private static StructureEnvelope.Membership Slave() =>
        new(Sid, "CASCADE", "SLAVE", "VALVE", From, new[] { new StructureEnvelope.Partner("TIC10403", "MASTER") });

    [Fact]
    public void Evidence_keeps_peers_exactly_and_adds_typed_links()
    {
        var json = StructureEnvelope.EvidenceJson(new[] { "FIC2", "TIC9" },
            new[] { new StructureEnvelope.LinkEntry("FIC2", "UPSTREAM_OF", "OUT"), new StructureEnvelope.LinkEntry("TIC9", "PEER", "IN") }, stepTest: true);
        json.Should().Be("""{"hasPeerLinks":true,"hasStepTest":true,"peers":["FIC2","TIC9"],"links":[{"loopId":"FIC2","relType":"UPSTREAM_OF","direction":"OUT"},{"loopId":"TIC9","relType":"PEER","direction":"IN"}]}""");
    }

    [Fact]
    public void Evidence_of_a_loop_without_links_is_unchanged_plus_an_empty_links_list()
    {
        StructureEnvelope.EvidenceJson(Array.Empty<string>(), Array.Empty<StructureEnvelope.LinkEntry>(), stepTest: false)
            .Should().Be("""{"hasPeerLinks":false,"hasStepTest":false,"peers":[],"links":[]}""");
    }

    [Fact]
    public void A_slave_carries_its_cascade_and_its_master()
    {
        StructureEnvelope.StructureJson("cas", new[] { Slave() }).Should().Be(
            """{"version":1,"normalMode":"CAS","memberships":[{"structureId":"6f1c2a5e-0000-4000-8000-000000000001","kind":"CASCADE","role":"SLAVE","outputDrives":"VALVE","validFrom":"2026-12-18T00:00:00Z","partners":[{"loopId":"TIC10403","role":"MASTER"}]}]}""");
    }

    [Fact]
    public void A_master_carries_its_slave_and_drives_its_set_point()
    {
        var master = new StructureEnvelope.Membership(Sid, "CASCADE", "MASTER", "SLAVE_SP", From.AddSeconds(0.25), new[] { new StructureEnvelope.Partner("FIC10402", "SLAVE") });
        StructureEnvelope.StructureJson(null, new[] { master }).Should().Be(
            """{"version":1,"normalMode":null,"memberships":[{"structureId":"6f1c2a5e-0000-4000-8000-000000000001","kind":"CASCADE","role":"MASTER","outputDrives":"SLAVE_SP","validFrom":"2026-12-18T00:00:00.25Z","partners":[{"loopId":"FIC10402","role":"SLAVE"}]}]}""");
    }

    [Fact]
    public void A_loop_in_no_structure_gets_an_explicit_empty_value()
    {
        var expected = """{"version":1,"normalMode":null,"memberships":[]}""";
        StructureEnvelope.StructureJson(null, null).Should().Be(expected);
        StructureEnvelope.StructureJson("  ", Array.Empty<StructureEnvelope.Membership>()).Should().Be(expected);
        var p = StructureEnvelope.StructureParameter(null, null);
        p["name"].Should().Be("cplm.loop.structure");
        p["value"].Should().Be(expected);
    }

    [Fact]
    public void The_memberships_rows_group_per_loop_and_structure_with_sorted_partners()
    {
        var other = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000002");
        var grouped = StructureEnvelope.Group(new (string, Guid, string, string, string?, DateTime, string?, string?)[]
        {
            ("TIC1", Sid, "CASCADE", "MASTER", "SLAVE_SP", From, "FIC1", "SLAVE"),
            ("FIC1", Sid, "CASCADE", "SLAVE", null, From, "TIC1", "MASTER"),
            ("FIC1", other, "CASCADE", "MASTER", "SLAVE_SP", From, "PIC7", "SLAVE"),
            ("LONE", other, "CASCADE", "MASTER", "SLAVE_SP", From, null, null),
        });
        grouped["FIC1"].Should().HaveCount(2);
        grouped["FIC1"].Select(m => m.Role).Should().Equal("SLAVE", "MASTER");   // ordered by kind, then structure id
        grouped["TIC1"].Single().Partners.Should().Equal(new StructureEnvelope.Partner("FIC1", "SLAVE"));
        grouped["LONE"].Single().Partners.Should().BeEmpty();
    }

    [Fact]
    public void The_envelope_keeps_its_order_and_ends_with_the_structure_for_every_loop()
    {
        var envelope = CpmLoopRegistryService.EvidenceEnvelope("FIC10402", new[] { "TIC10403" },
            new[] { new StructureEnvelope.LinkEntry("TIC10403", "UPSTREAM_OF", "OUT") }, stepTest: false,
            CpmLoopRegistryService.EngineeringParameter(null, "OP_TO_VALVE"), model: null,
            StructureEnvelope.StructureParameter("CAS", new[] { Slave() }));
        var root = JsonDocument.Parse(envelope).RootElement;
        root.GetProperty("calcInstanceId").GetString().Should().Be("FIC10402");
        var names = root.GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("name").GetString()).ToList();
        names.Should().Equal("cplm.loop.evidence", "cplm.loop.engineering", "cplm.loop.structure");
        var evidence = JsonDocument.Parse(root.GetProperty("parameters")[0].GetProperty("value").GetString()!).RootElement;
        evidence.GetProperty("peers").EnumerateArray().Select(e => e.GetString()).Should().Equal("TIC10403");
        evidence.GetProperty("hasPeerLinks").GetBoolean().Should().BeTrue();
        var structure = JsonDocument.Parse(root.GetProperty("parameters")[2].GetProperty("value").GetString()!).RootElement;
        structure.GetProperty("memberships")[0].GetProperty("partners")[0].GetProperty("loopId").GetString().Should().Be("TIC10403");
    }

    [Fact]
    public void Links_are_read_in_both_directions_and_peers_keep_their_old_definition()
    {
        StructureEnvelope.LinksSql.Should().Contain("WHERE from_loop_id = ANY(@ids)").And.Contain("WHERE to_loop_id = ANY(@ids)");
        CpmLoopRegistryService.PeerLinksSql.Should().Contain("rel_type = 'PEER'", "peers stay: outgoing of any type plus incoming PEER");
        StructureEnvelope.MembershipsSql.Should().Contain("s.status = 'CONFIRMED'").And.Contain("s.valid_from <= NOW()")
            .And.Contain("s.valid_to IS NULL OR s.valid_to > NOW()");
    }
}
