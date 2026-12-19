// CHG-357 (loop types Phase 5: ratio, split range, override, feedforward): the relaxed shapes, the structure settings checked
// per kind, and the rules checked when a Phase 5 structure becomes active. Pure, no database.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class StructurePhase5RulesTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);

    private static StructureMemberRequest M(string loop, string role) => new(loop, role, null, null);

    private static StructureRequest Req(string kind, string? settings, params StructureMemberRequest[] members) =>
        new(kind, null, null, settings is null ? null : JsonDocument.Parse(settings).RootElement, null, members);

    private static ValidStructure Ok(string kind, string? settings, params StructureMemberRequest[] members) =>
        ControlStructureRules.Validate(Req(kind, settings, members), Now);

    private static void Refused(string expected, string kind, string? settings, params StructureMemberRequest[] members) =>
        FluentActions.Invoking(() => ControlStructureRules.Validate(Req(kind, settings, members), Now))
            .Should().Throw<StructureValidationException>().WithMessage(expected);

    // ── shapes ──

    [Fact]
    public void Plant_structures_can_be_described_with_the_new_minimums()
    {
        Ok("RATIO", null, M("FIC2", "RATIO_SLAVE")).Members.Should().ContainSingle();
        Ok("SPLIT_RANGE", null, M("TIC10102", "MASTER")).Members.Should().ContainSingle();
        Ok("SPLIT_RANGE", null, M("HV1", "VALVE_A"), M("HV2", "VALVE_B")).Members.Should().HaveCount(2);
        Ok("SPLIT_RANGE", null, M("PIC1", "MASTER"), M("HV1", "VALVE_A")).Members.Should().HaveCount(2);
        Ok("FEEDFORWARD", null, M("TIC5", "SLAVE")).Members.Should().ContainSingle();
        Ok("FEEDFORWARD", null, M("TIC5", "SLAVE"), M("FI7", "FF_INPUT"), M("FI8", "FF_INPUT")).Members.Should().HaveCount(3);
    }

    [Fact]
    public void A_split_range_needs_its_controller_or_both_valve_loops()
    {
        Refused("*A split range needs its controller, or both valve loops.*", "SPLIT_RANGE", null, M("HV1", "VALVE_A"));
        Refused("*A split range has only one valve a*", "SPLIT_RANGE", null, M("PIC1", "MASTER"), M("HV1", "VALVE_A"), M("HV3", "VALVE_A"));
    }

    [Fact]
    public void The_other_minimums_still_hold()
    {
        Refused("*A ratio needs one ratio slave.*", "RATIO", null, M("FI1", "WILD_FLOW"));
        Refused("*A feedforward needs one slave.*", "FEEDFORWARD", null, M("FI7", "FF_INPUT"));
        Refused("*An override needs at least 2 candidate.*", "OVERRIDE", null, M("PIC1", "CANDIDATE"));
    }

    // ── settings ──

    [Fact]
    public void Valid_settings_are_stored_as_sent()
    {
        Ok("RATIO", """{"ratio":1.25,"ratioLowWildFlow":0,"note":"any key"}""", M("FIC2", "RATIO_SLAVE"))
            .ParametersJson.Should().Be("""{"ratio":1.25,"ratioLowWildFlow":0,"note":"any key"}""");
        Ok("SPLIT_RANGE", """{"aClosedAt":50,"aOpenAt":0,"bClosedAt":50,"bOpenAt":100,"splitDeadBand":2}""", M("PIC1", "MASTER"))
            .ParametersJson.Should().Contain("\"bOpenAt\":100");
    }

    [Theory]
    [InlineData("RATIO", """{"ratio":0}""", "The ratio must be a number above 0.")]
    [InlineData("RATIO", """{"ratio":"2"}""", "The ratio must be a number above 0.")]
    [InlineData("RATIO", """{"ratioLowWildFlow":-1}""", "The very low wild flow limit must be a number, 0 or more.")]
    [InlineData("SPLIT_RANGE", """{"aOpenAt":101}""", "Valve A open point must be a number from 0 to 100 (% of the controller output).")]
    [InlineData("SPLIT_RANGE", """{"bClosedAt":-5}""", "Valve B closed point must be a number from 0 to 100 (% of the controller output).")]
    [InlineData("SPLIT_RANGE", """{"bClosedAt":50,"bOpenAt":50}""", "Valve B cannot be closed and fully open at the same output.")]
    [InlineData("SPLIT_RANGE", """{"splitDeadBand":12}""", "The split dead band must be a number from 0 to 10.")]
    [InlineData("OVERRIDE", """{"selector":"MID"}""", "The selector must be LOW or HIGH.")]
    [InlineData("OVERRIDE", """{"selector":1}""", "The selector must be LOW or HIGH.")]
    public void Wrong_settings_are_refused_in_plain_words(string kind, string settings, string expected)
    {
        var members = kind switch
        {
            "RATIO" => new[] { M("FIC2", "RATIO_SLAVE") },
            "SPLIT_RANGE" => new[] { M("PIC1", "MASTER") },
            _ => new[] { M("PIC1", "CANDIDATE"), M("FIC1", "CANDIDATE") },
        };
        Refused(expected, kind, settings, members);
    }

    [Fact]
    public void All_setting_problems_come_in_one_message()
    {
        Refused("The ratio must be a number above 0. The very low wild flow limit must be a number, 0 or more.",
            "RATIO", """{"ratio":-1,"ratioLowWildFlow":-1}""", M("FIC2", "RATIO_SLAVE"));
    }

    [Fact]
    public void The_selector_is_stored_upper_case_and_other_kinds_keep_their_settings_untouched()
    {
        Ok("OVERRIDE", """{"selector":" low ","x":1}""", M("PIC1", "CANDIDATE"), M("FIC1", "CANDIDATE"))
            .ParametersJson.Should().Be("""{"selector":"LOW","x":1}""");
        Ok("OVERRIDE", """{ "selector": "HIGH" }""", M("PIC1", "CANDIDATE"), M("FIC1", "CANDIDATE"))
            .ParametersJson.Should().Be("""{ "selector": "HIGH" }""", "already upper case: the text is kept as sent");
        // a cascade's settings are not checked: a "ratio" of 0 on a cascade is stored as before
        ControlStructureRules.Validate(Req("CASCADE", """{"ratio":0}""", M("A", "MASTER"), M("B", "SLAVE")), Now)
            .ParametersJson.Should().Be("""{"ratio":0}""");
        Ok("FEEDFORWARD", """{"ratio":0}""", M("TIC5", "SLAVE")).ParametersJson.Should().Be("""{"ratio":0}""");
    }

    // ── the rules when a structure becomes active ──

    private static StructureConflicts.ActiveMember A(string kind, string loop, string role, string name = "Other") =>
        new(Guid.NewGuid(), name, kind, loop, role);

    private static StructureMember S(string loop, string role) => new(loop, role, null, "{}");

    [Fact]
    public void A_loop_takes_its_set_point_from_one_place()
    {
        var ratio = new[] { S("FIC2", "RATIO_SLAVE"), S("FI1", "WILD_FLOW") };
        FluentActions.Invoking(() => StructureConflicts.EnsureFits("RATIO", ratio, new[] { A("CASCADE", "fic2", "SLAVE", "Cascade TIC1 / FIC2") }))
            .Should().Throw<StructureConflictException>()
            .WithMessage("FIC2 already takes its set point from 'Cascade TIC1 / FIC2'. A loop takes its set point from one place: end that structure first.");
        StructureConflicts.Problems("RATIO", ratio, new[] { A("RATIO", "FIC2", "RATIO_SLAVE") }).Should().ContainSingle();
        StructureConflicts.Problems("CASCADE", new[] { S("TIC1", "MASTER"), S("FIC2", "SLAVE") }, new[] { A("RATIO", "FIC2", "RATIO_SLAVE") })
            .Should().ContainSingle().Which.Should().StartWith("FIC2 already takes its set point");
        StructureConflicts.Problems("CASCADE", new[] { S("TIC1", "MASTER"), S("FIC2", "SLAVE") }, new[] { A("CASCADE", "FIC2", "SLAVE") })
            .Should().BeEmpty("cascade to cascade keeps its own one-master rule");
        StructureConflicts.Problems("RATIO", ratio, new[] { A("CASCADE", "FIC2", "MASTER"), A("RATIO", "FI1", "WILD_FLOW") })
            .Should().BeEmpty("a ratio slave may be a cascade master, and a wild flow loop may serve several ratios");
    }

    [Fact]
    public void A_controller_runs_one_split_range_and_may_be_a_cascade_slave()
    {
        var split = new[] { S("TIC10102", "MASTER") };
        StructureConflicts.Problems("SPLIT_RANGE", split, new[] { A("SPLIT_RANGE", "TIC10102", "MASTER", "Split 1") })
            .Should().Equal("TIC10102 is already the controller of the split range 'Split 1'. End that split range first.");
        StructureConflicts.Problems("SPLIT_RANGE", split, new[] { A("CASCADE", "TIC10102", "SLAVE") }).Should().BeEmpty("a CAS-SPLIT loop");
        StructureConflicts.Problems("CASCADE", new[] { S("TIC1", "MASTER"), S("TIC10102", "SLAVE") }, new[] { A("SPLIT_RANGE", "TIC10102", "MASTER") })
            .Should().BeEmpty();
    }

    [Fact]
    public void A_loop_is_in_one_override_and_has_one_feedforward()
    {
        StructureConflicts.Problems("OVERRIDE", new[] { S("PIC1", "CANDIDATE"), S("FIC1", "CANDIDATE") }, new[] { A("OVERRIDE", "FIC1", "CANDIDATE", "Sel 1") })
            .Should().Equal("FIC1 is already in the override 'Sel 1'. A loop is in one override: end that one first.");
        StructureConflicts.Problems("FEEDFORWARD", new[] { S("TIC5", "SLAVE") }, new[] { A("FEEDFORWARD", "TIC5", "SLAVE", "FF 1") })
            .Should().Equal("TIC5 already has the feedforward 'FF 1'. A loop has one feedforward: end that one first.");
        StructureConflicts.Problems("FEEDFORWARD", new[] { S("TIC5", "SLAVE") }, new[] { A("CASCADE", "TIC5", "SLAVE") })
            .Should().BeEmpty("a cascade slave may also have a feedforward");
    }

    [Fact]
    public void Several_conflicts_come_in_one_message()
    {
        var active = new[] { A("OVERRIDE", "PIC1", "CANDIDATE", "Sel 1"), A("OVERRIDE", "FIC1", "CANDIDATE", "Sel 2") };
        FluentActions.Invoking(() => StructureConflicts.EnsureFits("OVERRIDE", new[] { S("PIC1", "CANDIDATE"), S("FIC1", "CANDIDATE") }, active))
            .Should().Throw<StructureConflictException>().WithMessage("PIC1 is already in the override 'Sel 1'.* FIC1 is already in the override 'Sel 2'.*");
    }
}
