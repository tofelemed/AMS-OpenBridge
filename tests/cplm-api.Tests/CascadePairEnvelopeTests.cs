// Loop types Phase 3 (CHG-294): a CASCADE membership of cplm.loop.structure gains "speedRatio" (the structure's newest cascade
// pair record) ONLY when one exists. Without one every envelope is byte-identical to Phase 1's (the strings below are the
// ones StructureEnvelopeTests pins). Pure, no database and no Kafka.
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class CascadePairEnvelopeTests
{
    private static readonly Guid Sid = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000001");
    private static readonly Guid Other = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000009");
    private static readonly DateTime From = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Phase 1's slave envelope, exactly as StructureEnvelopeTests.A_slave_carries_its_cascade_and_its_master pins it.</summary>
    private const string SlaveToday =
        """{"version":1,"normalMode":"CAS","memberships":[{"structureId":"6f1c2a5e-0000-4000-8000-000000000001","kind":"CASCADE","role":"SLAVE","outputDrives":"VALVE","validFrom":"2026-12-18T00:00:00Z","partners":[{"loopId":"TIC10403","role":"MASTER"}]}]}""";

    private static StructureEnvelope.Membership Slave(string kind = "CASCADE") =>
        new(Sid, kind, "SLAVE", "VALVE", From, new[] { new StructureEnvelope.Partner("TIC10403", "MASTER") });

    private static readonly EnvelopeSpeedRatio Good = new(5.2, "GOOD", "MODEL", null, 1_734_500_300_000,
        Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"), Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002"));

    private static Dictionary<string, List<StructureEnvelope.Membership>> Batch(params StructureEnvelope.Membership[] ms) =>
        new(StringComparer.Ordinal) { ["FIC10402"] = ms.ToList() };

    [Fact]
    public void A_structure_without_a_pair_record_is_byte_identical_to_today()
    {
        StructureEnvelope.StructureJson("cas", new[] { Slave() }).Should().Be(SlaveToday);
        // the batch read with no record for this structure (none at all, or only another structure's) changes nothing
        var none = StructureEnvelope.AttachSpeedRatios(Batch(Slave()), new Dictionary<Guid, EnvelopeSpeedRatio>());
        StructureEnvelope.StructureJson("cas", none["FIC10402"]).Should().Be(SlaveToday);
        var others = StructureEnvelope.AttachSpeedRatios(Batch(Slave()), new Dictionary<Guid, EnvelopeSpeedRatio> { [Other] = Good });
        StructureEnvelope.StructureJson("cas", others["FIC10402"]).Should().Be(SlaveToday);
    }

    [Fact]
    public void A_loop_with_no_memberships_is_unchanged()
    {
        var expected = """{"version":1,"normalMode":null,"memberships":[]}""";
        StructureEnvelope.StructureJson(null, null).Should().Be(expected);
        var batch = StructureEnvelope.AttachSpeedRatios(new Dictionary<string, List<StructureEnvelope.Membership>>(StringComparer.Ordinal),
            new Dictionary<Guid, EnvelopeSpeedRatio> { [Sid] = Good });
        StructureEnvelope.StructureJson(null, batch.GetValueOrDefault("FIC10402")).Should().Be(expected);
    }

    [Fact]
    public void A_cascade_with_a_pair_record_ends_with_speedRatio()
    {
        var batch = StructureEnvelope.AttachSpeedRatios(Batch(Slave()), new Dictionary<Guid, EnvelopeSpeedRatio> { [Sid] = Good });
        StructureEnvelope.StructureJson("cas", batch["FIC10402"]).Should().Be(
            SlaveToday[..^3] + ""","speedRatio":{"value":5.2,"state":"GOOD","basis":"MODEL","reason":null,"atMs":1734500300000,"innerEventId":"aaaaaaaa-0000-4000-8000-000000000001","outerEventId":"bbbbbbbb-0000-4000-8000-000000000002"}}]}""");
    }

    [Fact]
    public void An_unresolvable_ratio_sends_null_value_and_its_reason()
    {
        var unresolved = new EnvelopeSpeedRatio(null, "NOT_RESOLVABLE", "MODEL", "INNER_MODEL_MISSING", 1_734_500_300_000, null, null);
        var batch = StructureEnvelope.AttachSpeedRatios(Batch(Slave()), new Dictionary<Guid, EnvelopeSpeedRatio> { [Sid] = unresolved });
        StructureEnvelope.StructureJson("cas", batch["FIC10402"]).Should().EndWith(
            ""","speedRatio":{"value":null,"state":"NOT_RESOLVABLE","basis":"MODEL","reason":"INNER_MODEL_MISSING","atMs":1734500300000,"innerEventId":null,"outerEventId":null}}]}""");
    }

    [Fact]
    public void Only_a_cascade_membership_carries_it()
    {
        var ratio = Slave("RATIO") with { SpeedRatio = Good };
        StructureEnvelope.StructureJson(null, new[] { ratio }).Should().NotContain("speedRatio");
        var attached = StructureEnvelope.AttachSpeedRatios(Batch(Slave("RATIO")), new Dictionary<Guid, EnvelopeSpeedRatio> { [Sid] = Good });
        attached["FIC10402"].Single().SpeedRatio.Should().BeNull();
    }

    [Fact]
    public void The_model_states_are_sent_only_when_known_R02_M1()
    {
        var known = new EnvelopeSpeedRatio(5.0, "GOOD", "MODEL", null, 1_734_500_300_000, null, null, "validated", "CANDIDATE");
        var batch = StructureEnvelope.AttachSpeedRatios(Batch(Slave()), new Dictionary<Guid, EnvelopeSpeedRatio> { [Sid] = known });
        StructureEnvelope.StructureJson("cas", batch["FIC10402"]).Should().EndWith(
            ""","outerEventId":null,"innerModelState":"VALIDATED","outerModelState":"CANDIDATE"}}]}""");
        var unknown = known with { InnerModelState = null, OuterModelState = " " };
        unknown.ToJsonObject().Keys.Should().NotContain(new[] { "innerModelState", "outerModelState" });
    }
}
