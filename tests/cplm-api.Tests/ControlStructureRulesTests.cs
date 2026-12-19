// Loop types Phase 1 (docs/next-release/loop-types-phase1-design.md section 2): the structure rules - cascade shape, one
// master per slave, no circles, dates, approval and which kinds can be confirmed. Pure, no database.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class ControlStructureRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

    private static StructureMemberRequest M(string loop, string role, string? drives = null, string? parameters = null) =>
        new(loop, role, drives, parameters is null ? null : JsonDocument.Parse(parameters).RootElement);

    private static StructureRequest Cascade(params StructureMemberRequest[] members) =>
        new("cascade", null, null, null, null, members);

    [Fact]
    public void A_cascade_is_one_master_and_one_slave_and_the_master_drives_the_slave_set_point()
    {
        var v = ControlStructureRules.Validate(Cascade(M("TIC10403", "master"), M("FIC10402", "SLAVE", "valve")), Now);
        v.Kind.Should().Be("CASCADE");
        v.ValidFrom.Should().Be(Now);
        v.Name.Should().Be("Cascade TIC10403 / FIC10402");
        v.Members.Should().BeEquivalentTo(new[]
        {
            new StructureMember("TIC10403", "MASTER", "SLAVE_SP", "{}"),
            new StructureMember("FIC10402", "SLAVE", "VALVE", "{}"),
        });
    }

    [Theory]
    [InlineData("A cascade needs one slave.", "MASTER")]
    [InlineData("A cascade needs one master.", "SLAVE")]
    public void A_cascade_without_both_roles_is_refused(string expected, string onlyRole) =>
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("TIC1", onlyRole)), Now))
            .Should().Throw<StructureValidationException>().WithMessage($"*{expected}*");

    [Fact]
    public void A_cascade_with_two_slaves_or_a_foreign_role_is_refused()
    {
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("A", "MASTER"), M("B", "SLAVE"), M("C", "SLAVE")), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*only one slave*");
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("A", "MASTER"), M("B", "SLAVE"), M("C", "WILD_FLOW")), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*C: a cascade has no wild flow*");
    }

    [Fact]
    public void Master_and_slave_must_be_different_loops()
    {
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("TIC1", "MASTER"), M("tic1", "SLAVE")), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*listed twice*");
    }

    [Fact]
    public void A_master_whose_output_drives_a_valve_is_not_a_cascade_master()
    {
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("A", "MASTER", "VALVE"), M("B", "SLAVE")), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*master's output drives the slave's set point*");
    }

    [Fact]
    public void Unknown_kind_role_and_output_are_refused_in_plain_words()
    {
        FluentActions.Invoking(() => ControlStructureRules.Validate(new StructureRequest("loop", null, null, null, null, new[] { M("A", "MASTER") }), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*Choose a type*");
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("A", "BOSS"), M("B", "SLAVE")), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*A: choose a role*");
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("A", "MASTER"), M("B", "SLAVE", "PUMP")), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*B: the output drives a valve*");
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*Add the loops*");
    }

    [Fact]
    public void Member_settings_are_numbers_with_low_below_high()
    {
        var ok = ControlStructureRules.Validate(Cascade(M("A", "MASTER", null, """{"scaleLow":0,"scaleHigh":200,"bias":1.5}"""), M("B", "SLAVE")), Now);
        JsonDocument.Parse(ok.Members[0].ParametersJson).RootElement.GetProperty("scaleHigh").GetDouble().Should().Be(200);
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("A", "MASTER", null, """{"scaleLow":5,"scaleHigh":5}"""), M("B", "SLAVE")), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*scale high must be greater*");
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("A", "MASTER", null, """{"gain":2}"""), M("B", "SLAVE")), Now))
            .Should().Throw<StructureValidationException>().WithMessage("*'gain' is not a setting*");
    }

    [Fact]
    public void The_start_may_be_in_the_past_but_not_in_the_future()
    {
        var past = ControlStructureRules.Validate(Cascade(M("A", "MASTER"), M("B", "SLAVE")) with { ValidFrom = Now.AddDays(-30) }, Now);
        past.ValidFrom.Should().Be(Now.AddDays(-30));
        FluentActions.Invoking(() => ControlStructureRules.Validate(Cascade(M("A", "MASTER"), M("B", "SLAVE")) with { ValidFrom = Now.AddDays(1) }, Now))
            .Should().Throw<StructureValidationException>().WithMessage("*cannot be in the future*");
    }

    [Fact]
    public void Every_kind_can_be_proposed_with_its_own_roles()
    {
        ControlStructureRules.Validate(new StructureRequest("RATIO", null, null, null, null, new[] { M("F1", "RATIO_SLAVE"), M("F2", "WILD_FLOW") }), Now).Kind.Should().Be("RATIO");
        ControlStructureRules.Validate(new StructureRequest("SPLIT_RANGE", null, null, null, null, new[] { M("P1", "VALVE_A"), M("P2", "VALVE_B") }), Now).Kind.Should().Be("SPLIT_RANGE");
        ControlStructureRules.Validate(new StructureRequest("OVERRIDE", null, null, null, null, new[] { M("P1", "CANDIDATE"), M("P2", "CANDIDATE") }), Now).Kind.Should().Be("OVERRIDE");
        ControlStructureRules.Validate(new StructureRequest("FEEDFORWARD", null, null, null, null, new[] { M("F1", "FF_INPUT"), M("T1", "SLAVE") }), Now).Kind.Should().Be("FEEDFORWARD");
    }

    // ── approval ──

    // CHG-357 (loop types Phase 5): an Admin's structure is confirmed when it is ready; a cascade always is.
    [Theory]
    [InlineData("CASCADE", true, true, "CONFIRMED", false)]
    [InlineData("CASCADE", false, true, "PROPOSED", false)]
    [InlineData("RATIO", true, true, "CONFIRMED", false)]
    [InlineData("RATIO", true, false, "PROPOSED", true)]      // not ready: an Admin's ratio stays proposed, with the missing list
    [InlineData("RATIO", false, true, "PROPOSED", false)]
    public void Admins_confirm_a_ready_structure_at_once_engineers_propose(string kind, bool elevated, bool ready, string status, bool hasMessage)
    {
        var readiness = ready
            ? new ReadinessResult(true, Array.Empty<ReadinessItem>())
            : new ReadinessResult(false, new[] { new ReadinessItem("ratio", "Ratio", "MISSING", "F1", "RATIO_SP", "Enter the ratio.") });
        var (s, message) = ControlStructureRules.InitialStatus(kind, elevated, readiness);
        s.Should().Be(status);
        (message is not null).Should().Be(hasMessage);
        if (hasMessage) message.Should().Be("Saved as proposed: a ratio is not ready to confirm. Enter the ratio.");
    }

    [Fact]
    public void Admin_and_SuperAdmin_are_the_elevated_roles()
    {
        ControlStructureRules.ElevatedRole(new[] { "Engineer" }).Should().BeNull();
        ControlStructureRules.ElevatedRole(new[] { "admin" }).Should().Be("Admin");
        ControlStructureRules.ElevatedRole(new[] { "Engineer", "SuperAdmin" }).Should().Be("SuperAdmin");
    }

    [Fact]
    public void A_different_person_confirms_or_rejects()
    {
        FluentActions.Invoking(() => ControlStructureRules.EnsureCanDecide("PROPOSED", "eng1", "eng1", "ENG1", false, StructureActions.Confirm))
            .Should().Throw<StructureForbiddenException>().WithMessage("*different person must confirm*");
        FluentActions.Invoking(() => ControlStructureRules.EnsureCanDecide("PROPOSED", "eng1", "eng2", "eng2", false, StructureActions.Reject))
            .Should().Throw<StructureForbiddenException>("the last editor is an author too");
        FluentActions.Invoking(() => ControlStructureRules.EnsureCanDecide("PROPOSED", "eng1", "eng1", "eng3", false, StructureActions.Confirm)).Should().NotThrow();
        FluentActions.Invoking(() => ControlStructureRules.EnsureCanDecide("PROPOSED", "adm", "adm", "adm", true, StructureActions.Confirm)).Should().NotThrow();
        FluentActions.Invoking(() => ControlStructureRules.EnsureCanDecide("CONFIRMED", "eng1", null, "eng3", false, StructureActions.Confirm))
            .Should().Throw<StructureConflictException>().WithMessage("*Only a proposed structure*");
    }

    [Theory]
    [InlineData("RATIO", "ratio")]
    [InlineData("SPLIT_RANGE", "split range")]
    [InlineData("OVERRIDE", "override")]
    [InlineData("FEEDFORWARD", "feedforward")]
    public void A_structure_that_is_not_ready_gets_a_plain_409_list(string kind, string word)
    {
        FluentActions.Invoking(() => ControlStructureRules.EnsureReady(kind, new ReadinessResult(true, Array.Empty<ReadinessItem>()))).Should().NotThrow();
        var missing = new ReadinessResult(false, new[] { new ReadinessItem("x", "X", "MISSING", Detail: "Add the thing.") });
        FluentActions.Invoking(() => ControlStructureRules.EnsureReady(kind, missing))
            .Should().Throw<StructureConflictException>().WithMessage($"This {word} cannot be confirmed yet. Add the thing.");
    }

    // ── the cascade graph ──

    private static ControlStructureRules.CascadeEdge E(string master, string slave) => new(Guid.NewGuid(), $"Cascade {master} / {slave}", master, slave);

    [Fact]
    public void A_slave_has_one_master()
    {
        var active = new[] { E("TIC1", "FIC1") };
        FluentActions.Invoking(() => ControlStructureRules.EnsureOneMaster("fic1", active))
            .Should().Throw<StructureConflictException>().WithMessage("FIC1 is already the slave of 'Cascade TIC1 / FIC1' (master TIC1)*");
        FluentActions.Invoking(() => ControlStructureRules.EnsureOneMaster("FIC2", active)).Should().NotThrow();
    }

    [Fact]
    public void A_master_may_drive_several_slaves_and_a_slave_may_be_a_master_lower_down()
    {
        var active = new[] { E("A", "B"), E("A", "C"), E("B", "D") };
        ControlStructureRules.FindCircle("D", "E", active).Should().BeNull();
        ControlStructureRules.FindCircle("X", "A", active).Should().BeNull();
    }

    [Fact]
    public void A_chain_that_returns_to_its_start_is_a_circle()
    {
        var active = new[] { E("A", "B"), E("B", "C") };
        ControlStructureRules.FindCircle("C", "A", active).Should().Equal("C", "A", "B", "C");
        ControlStructureRules.FindCircle("b", "a", new[] { E("A", "B") }).Should().Equal("b", "a", "B");
        FluentActions.Invoking(() => ControlStructureRules.EnsureNoCircle("C", "A", active))
            .Should().Throw<StructureConflictException>().WithMessage("This cascade would close a circle: C → A → B → C.*");
    }

    [Fact]
    public void The_cascade_check_uses_the_new_master_and_slave()
    {
        var members = new[] { new StructureMember("C", "MASTER", "SLAVE_SP", "{}"), new StructureMember("A", "SLAVE", null, "{}") };
        FluentActions.Invoking(() => ControlStructureRules.EnsureCascadeFits(members, new[] { E("A", "B"), E("B", "C") }))
            .Should().Throw<StructureConflictException>().WithMessage("*circle*");
        FluentActions.Invoking(() => ControlStructureRules.EnsureCascadeFits(members, new[] { E("Z", "A") }))
            .Should().Throw<StructureConflictException>().WithMessage("A is already the slave*");
        FluentActions.Invoking(() => ControlStructureRules.EnsureCascadeFits(members, Array.Empty<ControlStructureRules.CascadeEdge>())).Should().NotThrow();
    }
}
