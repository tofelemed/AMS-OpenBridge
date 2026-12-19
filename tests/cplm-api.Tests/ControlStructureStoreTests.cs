// Loop types Phase 1: the structure lifecycle against the REAL traverse_cplm database (lab Postgres, TestDb), like the other
// registry integration tests. Probe loops ZZ_CS_* are created and deleted by the test (their structures go with them: the
// member rows cascade, the probe structures are deleted explicitly). The envelope re-publish is recorded by a stub.
using System.Reflection;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

[Trait("Category", "Integration")]
[Collection("instrument-bindings-lab")]   // writes the shared lab registry: serialised with the other lab tests
public sealed class ControlStructureStoreTests : IAsyncLifetime
{
    public class PublishRecorder : DispatchProxy
    {
        public List<IReadOnlyList<string>> Published { get; } = new();
        protected override object? Invoke(MethodInfo? m, object?[]? args)
        {
            if (m?.Name != nameof(ICpmLoopRegistryService.PublishEvidenceBatchAsync)) throw new NotSupportedException(m?.Name);
            Published.Add(((IReadOnlyList<string>)args![0]!).ToList());
            return Task.CompletedTask;
        }
    }

    private NpgsqlDataSource _db = null!;
    private ControlStructureStore _store = null!;
    private PublishRecorder _published = null!;
    private readonly string _p = "ZZ_CS_" + Guid.NewGuid().ToString("N")[..6] + "_";
    private string L(string n) => _p + n;
    private static readonly string[] Engineer = { "Engineer" };
    private static readonly string[] Admin = { "Admin" };

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        var proxy = DispatchProxy.Create<ICpmLoopRegistryService, PublishRecorder>();
        _published = (PublishRecorder)(object)proxy;
        _store = new ControlStructureStore(_db, proxy, NullLogger<ControlStructureStore>.Instance);
        await _store.ListAsync(null, null, null, default);   // ensures the schema
        await using var conn = await _db.OpenConnectionAsync();
        foreach (var n in new[] { "A", "B", "C", "D" })
            await conn.ExecuteAsync("""
                INSERT INTO cpm.loop_registry (loop_id, display_name, loop_type, site, monitoring, is_active)
                VALUES (@loop, 'structure probe', 'FIC', 'cs_site', '{"enabled":true}'::jsonb, @active)
                """, new { loop = L(n), active = n != "D" });
    }

    public async Task DisposeAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            DELETE FROM cpm.control_structure s WHERE EXISTS (SELECT 1 FROM cpm.control_structure_member m
                WHERE m.structure_id = s.structure_id AND m.loop_id LIKE @p || '%')
            """, new { p = _p });
        await conn.ExecuteAsync("DELETE FROM cpm.loop_registry WHERE loop_id LIKE @p || '%'", new { p = _p });
        await _db.DisposeAsync();
    }

    private StructureRequest Cascade(string master, string slave) =>
        new("CASCADE", null, null, null, null, new[] { new StructureMemberRequest(master, "MASTER", null, null), new StructureMemberRequest(slave, "SLAVE", "VALVE", null) });

    [Fact]
    public async Task An_engineer_proposes_a_different_person_confirms_and_both_members_are_republished()
    {
        var proposed = (await _store.CreateAsync(Cascade(L("A").ToLowerInvariant(), L("B")), "eng1", Engineer, default)).Structure;
        proposed.Status.Should().Be("PROPOSED");
        proposed.Members.Select(m => m.LoopId).Should().BeEquivalentTo(new[] { L("A"), L("B") }, "members take the registry's casing");
        _published.Published.Should().BeEmpty("a proposal is not active");

        await FluentActions.Awaiting(() => _store.ConfirmAsync(proposed.StructureId, null, "eng1", Engineer, default))
            .Should().ThrowAsync<StructureForbiddenException>();
        var confirmed = (await _store.ConfirmAsync(proposed.StructureId, "checked on the DCS", "eng2", Engineer, default)).Structure;
        confirmed.Status.Should().Be("CONFIRMED");
        confirmed.ConfirmedBy.Should().Be("eng2");
        _published.Published.Single().Should().BeEquivalentTo(new[] { L("A"), L("B") });

        var history = await _store.HistoryAsync(proposed.StructureId, default);
        history!.Select(h => h.Action).Should().Equal("PROPOSE", "CONFIRM");
    }

    [Fact]
    public async Task An_admin_confirms_directly_and_a_second_master_or_a_circle_is_refused()
    {
        var first = (await _store.CreateAsync(Cascade(L("A"), L("B")), "adm", Admin, default)).Structure;
        first.Status.Should().Be("CONFIRMED");
        (await _store.HistoryAsync(first.StructureId, default))!.Select(h => h.Action).Should().Equal("PROPOSE", "CONFIRM");

        await FluentActions.Awaiting(() => _store.CreateAsync(Cascade(L("C"), L("B")), "adm", Admin, default))
            .Should().ThrowAsync<StructureConflictException>().WithMessage("*already the slave*");
        (await _store.CreateAsync(Cascade(L("B"), L("C")), "adm", Admin, default)).Structure.Status.Should().Be("CONFIRMED");
        await FluentActions.Awaiting(() => _store.CreateAsync(Cascade(L("C"), L("A")), "adm", Admin, default))
            .Should().ThrowAsync<StructureConflictException>().WithMessage("*circle*");
    }

    [Fact]
    public async Task Retired_or_unknown_loops_cannot_be_members()
    {
        await FluentActions.Awaiting(() => _store.CreateAsync(Cascade(L("A"), L("D")), "eng1", Engineer, default))
            .Should().ThrowAsync<StructureValidationException>().WithMessage("*is retired*");
        await FluentActions.Awaiting(() => _store.CreateAsync(Cascade(L("A"), L("NOPE")), "eng1", Engineer, default))
            .Should().ThrowAsync<StructureValidationException>().WithMessage("*not a registered loop*");
    }

    [Fact]
    public async Task A_ratio_that_is_not_ready_stays_proposed_a_proposal_is_edited_and_ending_tells_the_members()
    {
        // CHG-357: a ratio without its ratio (no setting, no ratio set point signal) is not ready
        var ratio = (await _store.CreateAsync(new StructureRequest("RATIO", null, null, null, null, new[]
            { new StructureMemberRequest(L("A"), "RATIO_SLAVE", null, null), new StructureMemberRequest(L("B"), "WILD_FLOW", null, null) }), "adm", Admin, default));
        ratio.Structure.Status.Should().Be("PROPOSED");
        ratio.Message.Should().Contain("is not ready to confirm").And.Contain("Enter the ratio");
        await FluentActions.Awaiting(() => _store.ConfirmAsync(ratio.Structure.StructureId, null, "eng2", Engineer, default))
            .Should().ThrowAsync<StructureConflictException>().WithMessage("This ratio cannot be confirmed yet.*Enter the ratio*");

        var edited = (await _store.EditAsync(ratio.Structure.StructureId, Cascade(L("A"), L("C")), "eng3", default)).Structure;
        edited.Kind.Should().Be("CASCADE");
        edited.UpdatedBy.Should().Be("eng3");
        await FluentActions.Awaiting(() => _store.ConfirmAsync(edited.StructureId, null, "eng3", Engineer, default))
            .Should().ThrowAsync<StructureForbiddenException>("the last editor cannot confirm their own change");
        await _store.ConfirmAsync(edited.StructureId, null, "eng4", Engineer, default);
        await FluentActions.Awaiting(() => _store.EditAsync(edited.StructureId, Cascade(L("A"), L("B")), "eng3", default))
            .Should().ThrowAsync<StructureConflictException>().WithMessage("Only a proposed structure can be changed*");

        _published.Published.Clear();
        var ended = (await _store.RetireAsync(edited.StructureId, new StructureRetireRequest(null, "re-piped"), "eng4", default)).Structure;
        ended.Status.Should().Be("RETIRED");
        ended.ValidTo.Should().NotBeNull();
        _published.Published.Single().Should().BeEquivalentTo(new[] { L("A"), L("C") }, "both loops are told they left");
        (await _store.HistoryAsync(edited.StructureId, default))!.Select(h => h.Action).Should().Equal("PROPOSE", "EDIT", "CONFIRM", "RETIRE");
        await FluentActions.Awaiting(() => _store.RetireAsync(edited.StructureId, null, "eng4", default)).Should().ThrowAsync<StructureConflictException>();
    }

    // CHG-357 (loop types Phase 5): readiness from settings and declared registry signals; one set point source per loop
    [Fact]
    public async Task A_ready_phase5_structure_confirms_and_the_phase5_rules_hold()
    {
        StructureRequest Ratio(string slave, string wild) => new("RATIO", null, null, JsonDocument.Parse("""{"ratio":1.5}""").RootElement, null, new[]
            { new StructureMemberRequest(slave, "RATIO_SLAVE", null, null), new StructureMemberRequest(wild, "WILD_FLOW", null, null) });
        var ratio = await _store.CreateAsync(Ratio(L("A"), L("B")), "adm", Admin, default);
        ratio.Structure.Status.Should().Be("CONFIRMED");
        ratio.Message.Should().BeNull();
        await FluentActions.Awaiting(() => _store.CreateAsync(Ratio(L("A"), L("C")), "adm", Admin, default))
            .Should().ThrowAsync<StructureConflictException>().WithMessage("*takes its set point from one place*");
        await FluentActions.Awaiting(() => _store.CreateAsync(Cascade(L("C"), L("A")), "adm", Admin, default))
            .Should().ThrowAsync<StructureConflictException>().WithMessage("*takes its set point from one place*");

        var ff = new StructureRequest("FEEDFORWARD", null, null, null, null, new[] { new StructureMemberRequest(L("C"), "SLAVE", null, null) });
        (await _store.DraftReadinessAsync(ff, default)).Readiness.Ready.Should().BeFalse();
        await using (var conn = await _db.OpenConnectionAsync())
        {
            await conn.ExecuteAsync(MemberSignals.TagMapRoleDdl(CpmLoopRegistryService.RequiredRoles.Concat(CpmLoopRegistryService.OptionalRoles)));
            await conn.ExecuteAsync("INSERT INTO cpm.loop_tag_map (loop_id, signal_role, uns_path) VALUES (@l, 'FF', 'zz/probe/ff')", new { l = L("C") });
        }
        var proposed = (await _store.CreateAsync(ff, "eng1", Engineer, default)).Structure;
        var readiness = (await _store.ReadinessAsync(proposed.StructureId, default))!.Value.Readiness;
        readiness.Ready.Should().BeTrue();
        readiness.Items.Select(i => i.Key).Should().Equal("ffSignal", "ffOn");
        (await _store.ConfirmAsync(proposed.StructureId, null, "eng2", Engineer, default)).Structure.Status.Should().Be("CONFIRMED");
    }

    [Fact]
    public async Task A_rejected_proposal_never_was_in_force()
    {
        var p = (await _store.CreateAsync(Cascade(L("A"), L("B")), "eng1", Engineer, default)).Structure;
        var rejected = (await _store.RejectAsync(p.StructureId, "wrong pair", "eng2", Engineer, default)).Structure;
        rejected.Status.Should().Be("RETIRED");
        rejected.ValidTo.Should().Be(rejected.ValidFrom);
        _published.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Normal_mode_is_set_validated_cleared_and_republished()
    {
        (await _store.SetNormalModeAsync(L("A").ToLowerInvariant(), "cas", default))!.NormalMode.Should().Be("CAS");
        (await _store.GetNormalModeAsync(L("A"), default))!.NormalMode.Should().Be("CAS");
        _published.Published.Single().Should().Equal(L("A"));
        (await _store.SetNormalModeAsync(L("A"), null, default))!.NormalMode.Should().BeNull();
        await FluentActions.Awaiting(() => _store.SetNormalModeAsync(L("A"), "AUTO", default)).Should().ThrowAsync<StructureValidationException>();
        await FluentActions.Awaiting(() => _store.SetNormalModeAsync(L("D"), "MAN", default)).Should().ThrowAsync<StructureConflictException>();
        (await _store.SetNormalModeAsync(L("NOPE"), "MAN", default)).Should().BeNull();
    }
    [Fact]
    public async Task Retiring_a_member_loop_ends_its_structures_and_republishes_the_partner()
    {
        var cascade = (await _store.CreateAsync(Cascade(L("A"), L("B")), "adm", Admin, default)).Structure;
        var proposal = (await _store.CreateAsync(new StructureRequest("RATIO", null, null, null, null, new[]
            { new StructureMemberRequest(L("A"), "RATIO_SLAVE", null, null), new StructureMemberRequest(L("C"), "WILD_FLOW", null, null) }), "eng1", Engineer, default)).Structure;
        _published.Published.Clear();
        IReadOnlyList<string> republish;
        await using (var conn = await _db.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await conn.ExecuteAsync("UPDATE cpm.loop_registry SET is_active = FALSE WHERE loop_id = @l", new { l = L("A") }, tx);
            republish = await ControlStructureStore.EndForDepartingLoopsAsync(conn, tx, new[] { L("A") }, "eng9", deleted: false);
            await tx.CommitAsync();
        }
        republish.Should().BeEquivalentTo(new[] { L("A"), L("B"), L("C") });
        foreach (var id in new[] { cascade.StructureId, proposal.StructureId })
        {
            var s = (await _store.GetAsync(id, default))!;
            s.Status.Should().Be("RETIRED");
            s.RetiredBy.Should().Be("eng9");
            s.ValidTo.Should().NotBeNull();
            (await _store.HistoryAsync(id, default))!.Last().Note.Should().Be($"member loop {L("A")} retired");
        }
    }

    [Fact]
    public async Task Deleting_a_member_loop_records_the_end_before_the_member_row_goes()
    {
        var cascade = (await _store.CreateAsync(Cascade(L("A"), L("B")), "adm", Admin, default)).Structure;
        await using (var conn = await _db.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            (await ControlStructureStore.EndForDepartingLoopsAsync(conn, tx, new[] { L("B") }, "adm", deleted: true)).Should().Equal(L("A"));
            await conn.ExecuteAsync("DELETE FROM cpm.loop_registry WHERE loop_id = @l", new { l = L("B") }, tx);
            await tx.CommitAsync();
        }
        var history = (await _store.HistoryAsync(cascade.StructureId, default))!;
        history.Last().Action.Should().Be("RETIRE");
        history.Last().Note.Should().Be($"member loop {L("B")} deleted");
        history.Last().Before!.Value.GetProperty("members").GetArrayLength().Should().Be(2, "the partner is still known in the history");
        (await _store.GetAsync(cascade.StructureId, default))!.Members.Select(m => m.LoopId).Should().Equal(L("A"));
    }
}
