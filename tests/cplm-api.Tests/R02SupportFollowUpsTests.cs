// CHG-399 (follow-up of R02 workstream D, CHG-420): a recalculation's structure timeline carries the loop's required duty, as the
// live envelope does, so a recalculated window gets the same required-duty verdict. Pure, no database.
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class R02SupportFollowUpsTests
{
    private static readonly Guid Sid = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000399");
    private const string Duty = """{"kind":"EXCEPT_MODES","exceptModes":["AUT"]}""";

    private static IReadOnlyList<StructureSegment> Build(IReadOnlyDictionary<string, string?>? duties)
    {
        var b = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var bms = new DateTimeOffset(b).ToUnixTimeMilliseconds();
        var members = new[] { new TimelineMember(Sid, "FIC-1", "SLAVE", "VALVE"), new TimelineMember(Sid, "TIC-1", "MASTER", "SLAVE_SP") };
        var modes = new Dictionary<string, string?> { ["FIC-1"] = "CAS", ["TIC-1"] = "AUT" };
        var structure = new TimelineStructure(Sid, "CASCADE", "CONFIRMED", b, null, b, null);
        return StructureTimeline.Build(new[] { "FIC-1" }, bms, bms + 3_600_000L, new[] { structure }, members, modes,
            Array.Empty<TimelinePairRecord>(), null, duties);
    }

    [Fact]
    public void A_recalculation_segment_carries_the_required_duty_as_the_live_envelope_does()
    {
        var segs = Build(new Dictionary<string, string?> { ["fic-1"] = Duty, ["TIC-1"] = null });
        var slave = segs.Single(x => x.LoopId == "FIC-1").Structure;
        slave.Should().StartWith("{\"version\":1,\"normalMode\":\"CAS\",\"requiredDuty\":" + Duty + ",\"memberships\":[");
        // the live envelope's value for the same loop and memberships (StructureEnvelope.StructureJson with the stored duty)
        var memberships = new[]
        {
            new StructureEnvelope.Membership(Sid, "CASCADE", "SLAVE", "VALVE", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                new[] { new StructureEnvelope.Partner("TIC-1", "MASTER") }),
        };
        slave.Should().Be(StructureEnvelope.StructureJson("CAS", memberships, Duty));
        segs.Single(x => x.LoopId == "TIC-1").Structure.Should().NotContain("requiredDuty", "no duty declared: no key, as live");
    }

    [Fact]
    public void Without_a_declared_duty_the_segments_are_exactly_as_before()
    {
        var before = Build(null);
        Build(new Dictionary<string, string?>()).Should().Equal(before);
        Build(new Dictionary<string, string?> { ["FIC-1"] = """{"kind":"SOMETIMES"}""" }).Should().Equal(before, "an unreadable stored duty is never sent");
        before.Should().OnlyContain(s => !s.Structure.Contains("requiredDuty"));
    }

    [Fact]
    public void The_registry_read_selects_the_required_duty()
    {
        StructureTimelineReader.RegistrySql.Should().Contain("required_duty::text AS RequiredDuty");
    }
}
