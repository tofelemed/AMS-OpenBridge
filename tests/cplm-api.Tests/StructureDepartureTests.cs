// Loop types Phase 1, owner decision Q4: a structure ends when one of its loops is retired or deleted. The pure plan: which
// open structures end, the loop named in the history note, and which loops are re-published. No database.
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class StructureDepartureTests
{
    private static readonly Guid S1 = Guid.Parse("00000000-0000-4000-8000-000000000001");
    private static readonly Guid S2 = Guid.Parse("00000000-0000-4000-8000-000000000002");
    private static readonly Guid S3 = Guid.Parse("00000000-0000-4000-8000-000000000003");

    private static StructureDeparture.OpenStructure Open(Guid id, params string[] members) => new(id, members);

    [Fact]
    public void A_retired_master_ends_its_cascade_and_both_loops_are_republished()
    {
        var plan = StructureDeparture.For(new[] { Open(S1, "TIC1", "FIC1") }, new[] { "tic1" }, republishDeparting: true);
        plan.Endings.Should().Equal(new StructureDeparture.Ending(S1, "TIC1"));
        plan.Republish.Should().Equal("FIC1", "TIC1");
    }

    [Fact]
    public void A_deleted_loop_ends_its_structures_and_only_the_survivors_are_republished()
    {
        var plan = StructureDeparture.For(new[] { Open(S1, "TIC1", "FIC1"), Open(S2, "FIC1", "PIC7"), Open(S3, "LIC2", "FIC9") },
            new[] { "FIC1" }, republishDeparting: false);
        plan.Endings.Select(e => e.StructureId).Should().Equal(S1, S2);
        plan.Endings.Should().OnlyContain(e => e.DepartingLoop == "FIC1");
        plan.Republish.Should().Equal("PIC7", "TIC1");
    }

    [Fact]
    public void Two_departing_members_end_the_structure_once()
    {
        var plan = StructureDeparture.For(new[] { Open(S1, "TIC1", "FIC1") }, new[] { "TIC1", "FIC1" }, republishDeparting: false);
        plan.Endings.Should().Equal(new StructureDeparture.Ending(S1, "FIC1"));
        plan.Republish.Should().BeEmpty();
    }

    [Fact]
    public void A_loop_in_no_structure_changes_nothing()
    {
        var plan = StructureDeparture.For(new[] { Open(S1, "TIC1", "FIC1") }, new[] { "LIC5" }, republishDeparting: true);
        plan.Endings.Should().BeEmpty();
        plan.Republish.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, "member loop FIC1 retired")]
    [InlineData(true, "member loop FIC1 deleted")]
    public void The_history_note_names_the_loop(bool deleted, string note) => StructureDeparture.Note("FIC1", deleted).Should().Be(note);
}
