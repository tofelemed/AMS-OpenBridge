// Loop types H1 (CHG-282, CHG-283, CHG-285): link rules (a replacement ends the old link), suggestions from the tag number
// and device type, the dropdown, and the coverage list. Pure: no database.
using FluentAssertions;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class InstrumentLinkTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private static InstrumentRecord Dev(string tag, string type, string lifecycle = "OPERATIONAL") =>
        new(TagKey.Normalize(tag), tag, null, type, null, null, null, "AREA-100", "U-104", lifecycle, null, null);

    private static InstrumentLinkView Link(string role, string tag, string kind, DateTime from, DateTime? to = null, string loop = "FIC10409") =>
        new(Guid.NewGuid(), loop, role, TagKey.Normalize(tag), kind, from, to, "USER", null, "eng", from, null, null);

    private static CreateLinkRequest Req(string role, string tag, string? kind = null, DateTime? from = null) =>
        new(role, tag, kind, from, null, null);

    // ── H1.3 link rules ──────────────────────────────────────────────────────

    [Fact]
    public void Kind_defaults_to_valve_positioner_for_VP_and_primary_otherwise()
    {
        InstrumentLinkRules.Check(Req("vp", "FV-10409"), Dev("FV-10409", "Valve Positioner"), Now).Kind.Should().Be(LinkKinds.ValvePositioner);
        var pv = InstrumentLinkRules.Check(Req("PV", "FT-10409"), Dev("FT-10409", "Flow Transmitter"), Now);
        pv.Kind.Should().Be(LinkKinds.Primary);
        pv.ValidFrom.Should().Be(Now);
    }

    [Fact]
    public void Refuses_decommissioned_devices_unknown_kinds_and_future_starts()
    {
        FluentActions.Invoking(() => InstrumentLinkRules.Check(Req("PV", "LT_40101"), Dev("LT_40101", "Level", "DECOMMISSIONED"), Now))
            .Should().Throw<InstrumentConflictException>().WithMessage("*decommissioned*");
        FluentActions.Invoking(() => InstrumentLinkRules.Check(Req("PV", "FT-1", "spare"), Dev("FT-1", "Flow"), Now))
            .Should().Throw<InstrumentValidationException>();
        FluentActions.Invoking(() => InstrumentLinkRules.Check(Req("PV", "FV-1", LinkKinds.ValvePositioner), Dev("FV-1", "Valve Positioner"), Now))
            .Should().Throw<InstrumentValidationException>().WithMessage("*valve position*");
        FluentActions.Invoking(() => InstrumentLinkRules.Check(Req("PV", "FT-1", null, Now.AddHours(1)), Dev("FT-1", "Flow"), Now))
            .Should().Throw<InstrumentValidationException>().WithMessage("*future*");
        FluentActions.Invoking(() => InstrumentLinkRules.Check(Req("PV", "NOPE"), null, Now)).Should().Throw<InstrumentNotFoundException>();
    }

    [Fact]
    public void Replacing_a_primary_device_ends_the_old_link_at_the_new_start()
    {
        var old = Link("PV", "FT-10409", LinkKinds.Primary, Now.AddDays(-30));
        var plan = new LinkPlan("PV", "FT-10409B", LinkKinds.Primary, Now.AddDays(-1));
        InstrumentLinkRules.Replaces(plan, new[] { old, Link("VP", "FV-10409", LinkKinds.ValvePositioner, Now.AddDays(-30)) })
            .Should().BeSameAs(old);
    }

    [Fact]
    public void A_replacement_cannot_start_before_the_current_link_or_cut_closed_history()
    {
        var current = Link("PV", "FT-A", LinkKinds.Primary, Now.AddDays(-2));
        FluentActions.Invoking(() => InstrumentLinkRules.Replaces(new LinkPlan("PV", "FT-B", LinkKinds.Primary, Now.AddDays(-3)), new[] { current }))
            .Should().Throw<InstrumentConflictException>().WithMessage("*must start later*");
        var closed = Link("PV", "FT-A", LinkKinds.Primary, Now.AddDays(-10), Now.AddDays(-5));
        FluentActions.Invoking(() => InstrumentLinkRules.Replaces(new LinkPlan("PV", "FT-B", LinkKinds.Primary, Now.AddDays(-7)), new[] { closed }))
            .Should().Throw<InstrumentConflictException>();
        InstrumentLinkRules.Replaces(new LinkPlan("PV", "FT-B", LinkKinds.Primary, Now.AddDays(-4)), new[] { closed }).Should().BeNull();
    }

    [Fact]
    public void Several_redundant_devices_are_allowed_but_never_the_same_device_twice()
    {
        var links = new[] { Link("PV", "FT-A", LinkKinds.Primary, Now.AddDays(-5)), Link("PV", "FT-B", LinkKinds.Redundant, Now.AddDays(-5)) };
        InstrumentLinkRules.Replaces(new LinkPlan("PV", "FT-C", LinkKinds.Redundant, Now), links).Should().BeNull();
        FluentActions.Invoking(() => InstrumentLinkRules.Replaces(new LinkPlan("PV", "FT-B", LinkKinds.Redundant, Now), links))
            .Should().Throw<InstrumentConflictException>().WithMessage("*already linked*");
    }

    [Fact]
    public void Ending_a_link_needs_an_open_link_and_an_end_after_its_start()
    {
        var open = Link("PV", "FT-A", LinkKinds.Primary, Now.AddDays(-1));
        InstrumentLinkRules.CheckEnd(open, null, Now).Should().Be(Now);
        FluentActions.Invoking(() => InstrumentLinkRules.CheckEnd(open, Now.AddDays(-2), Now)).Should().Throw<InstrumentValidationException>();
        FluentActions.Invoking(() => InstrumentLinkRules.CheckEnd(open with { ValidTo = Now.AddHours(-1) }, null, Now))
            .Should().Throw<InstrumentConflictException>().WithMessage("*already ended*");
    }

    // ── H1.4 suggestions ─────────────────────────────────────────────────────

    private static readonly InstrumentRecord[] Catalogue =
    {
        Dev("FT-10409", "Flow Transmitter"), Dev("FV-10409", "Valve Positioner"), Dev("TT-10409", "Temperature Transmitter"),
        Dev("FT-10410", "Flow Transmitter"), Dev("PV10320A", "Valve Positioner"), Dev("PV10320B", "Valve Positioner"),
        Dev("PT_10320FF", "Pressure Transmitter"), Dev("FIT10411", "Flow Transmitter"), Dev("FV10411", "Valve Positioner", "DECOMMISSIONED"),
    };

    [Fact]
    public void Suggests_the_transmitter_and_the_valve_with_the_loop_number()
    {
        var s = InstrumentSuggestions.ForLoop("FIC10409", Catalogue, Array.Empty<InstrumentLinkView>());
        s.Select(x => (x.SignalRole, x.Kind, x.TagKey)).Should().Equal(
            ("PV", LinkKinds.Primary, "FT-10409"), ("VP", LinkKinds.ValvePositioner, "FV-10409"));
    }

    [Fact]
    public void Separators_the_FF_suffix_and_twin_valves_are_handled()
    {
        var s = InstrumentSuggestions.ForLoop("PIC10320", Catalogue, Array.Empty<InstrumentLinkView>());
        s.Single(x => x.SignalRole == "PV").TagKey.Should().Be("PT_10320FF");
        s.Where(x => x.SignalRole == "VP").Should().HaveCount(2).And.OnlyContain(x => x.TwinValve);
    }

    [Fact]
    public void Decommissioned_and_already_linked_devices_are_not_suggested()
    {
        var s = InstrumentSuggestions.ForLoop("FIC10411", Catalogue, Array.Empty<InstrumentLinkView>());
        s.Should().ContainSingle().Which.TagKey.Should().Be("FIT10411");
        InstrumentSuggestions.ForLoop("FIC10409", Catalogue, new[] { Link("PV", "FT-10409", LinkKinds.Primary, Now) })
            .Should().ContainSingle().Which.SignalRole.Should().Be("VP");
        InstrumentSuggestions.ForLoop("not a tag", Catalogue, Array.Empty<InstrumentLinkView>()).Should().BeEmpty();
    }

    [Fact]
    public void A_device_type_that_does_not_fit_is_not_suggested()
    {
        var odd = new[] { Dev("FT-20001", "Valve Positioner"), Dev("FV-20001", "Flow Transmitter") };
        InstrumentSuggestions.ForLoop("FIC20001", odd, Array.Empty<InstrumentLinkView>()).Should().BeEmpty();
    }

    [Fact]
    public void The_dropdown_lists_fitting_devices_suggested_first()
    {
        var valves = InstrumentSuggestions.Options(Catalogue, "VP", LinkKinds.ValvePositioner, null, new[] { "PV10320B" }, 50);
        valves.Select(d => d.TagKey).Should().Equal("PV10320B", "FV-10409", "PV10320A");
        var pv = InstrumentSuggestions.Options(Catalogue, "PV", LinkKinds.Primary, "104", Array.Empty<string>(), 50);
        pv.Select(d => d.TagKey).Should().Equal("FIT10411", "FT-10409", "FT-10410", "TT-10409");
    }

    // ── H1.6 coverage ────────────────────────────────────────────────────────

    [Fact]
    public void Coverage_lists_loops_without_a_device_silent_devices_and_unknown_tags()
    {
        var loops = new[]
        {
            new CoverageLoop("FIC10409", "Flow", "104", true), new CoverageLoop("FIC10410", "Flow", "104", true),
            new CoverageLoop("SIC50001", "Drive", "500", false),
        };
        var links = new[]
        {
            Link("PV", "FT-10409", LinkKinds.Primary, Now), Link("VP", "FV-10409", LinkKinds.ValvePositioner, Now),
            Link("PV", "FT-10410", LinkKinds.Primary, Now, loop: "FIC10410"),
        };
        var states = new Dictionary<string, DeviceState>
        {
            ["FT-10409"] = DeviceState.Empty with { State = "OK", StateSource = "PRM", FirstSeenAt = Now },
            ["FV-10409"] = DeviceState.Empty with { State = "M", StateSource = "IMPORT" },
            ["XX-1"] = DeviceState.Empty with { State = "F", StateSource = "PRM", FirstSeenAt = Now, PrmTagName = "XX 1", MessageCount = 2 },
        };
        var r = InstrumentCoverage.Build(loops, Catalogue.Take(4).ToList(), links, states);
        r.LoopsWithoutDevice.Select(g => (g.LoopId, string.Join("+", g.Missing))).Should().Equal(("FIC10410", "VALVE"), ("SIC50001", "PV"));
        r.DevicesNeverReported.Select(d => d.TagKey).Should().Equal("FT-10410", "FV-10409", "TT-10409");
        r.DevicesNeverReported.Single(d => d.TagKey == "FV-10409").ImportedState.Should().Be("M");
        r.DevicesNeverReported.First().Linked.Should().BeTrue();
        r.UnknownTags.Should().ContainSingle().Which.TagName.Should().Be("XX 1");
    }
}
