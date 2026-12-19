// Loop types Phase 1 (design section 2): propose / confirm / reject / edit / retire, and a loop's normal mode. Each write is
// one transaction behind one advisory lock, so two people confirming crossing cascades cannot both pass the checks.
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Structures;

public sealed partial class ControlStructureStore
{
    /// <summary>Saves a new structure: CONFIRMED when an Admin / SuperAdmin saves a ready structure (CHG-357: a cascade is
    /// always ready; the other kinds when their signals and settings are there), otherwise PROPOSED.</summary>
    public async Task<StructureResult> CreateAsync(StructureRequest? req, string actor, IReadOnlyList<string> roles, CancellationToken ct)
    {
        var v = ControlStructureRules.Validate(req, DateTime.UtcNow);
        var elevated = ControlStructureRules.ElevatedRole(roles);
        await EnsureSchemaAsync(ct);
        var id = Guid.NewGuid();
        StructureView after;
        string? message;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await LockAsync(conn, tx);
            var members = await ResolveMembersAsync(conn, tx, v.Members);
            var readiness = await ReadinessOfAsync(conn, tx, v.Kind, members.Select(m => (m.LoopId, m.Role)).ToList(), v.ParametersJson);
            (var status, message) = ControlStructureRules.InitialStatus(v.Kind, elevated is not null, readiness);
            if (status == StructureStatuses.Confirmed)
                await EnsureActivationFitsAsync(conn, tx, v.Kind, members, v.ValidFrom, null);   // CHG-357: + the Phase 5 rules
            else if (v.Kind == StructureKinds.Cascade)
                ControlStructureRules.EnsureCascadeFits(members, await ActiveCascadesAsync(conn, tx, v.ValidFrom, null));
            await conn.ExecuteAsync("""
                INSERT INTO cpm.control_structure (structure_id, kind, name, status, valid_from, parameters, note, created_by, updated_by)
                VALUES (@id, @kind, @name, 'PROPOSED', @from, @parameters::jsonb, @note, @actor, @actor)
                """, new { id, kind = v.Kind, name = v.Name, from = v.ValidFrom, parameters = v.ParametersJson, note = v.Note, actor }, tx);
            await InsertMembersAsync(conn, tx, id, members);
            var proposed = (await LoadAsync(conn, tx, id, forUpdate: false))!;
            await RecordAsync(conn, tx, id, StructureActions.Propose, null, proposed, actor, v.Note);
            after = proposed;
            if (status == StructureStatuses.Confirmed)
            {
                await conn.ExecuteAsync("""
                    UPDATE cpm.control_structure SET status = 'CONFIRMED', confirmed_by = @actor, confirmed_at = NOW() WHERE structure_id = @id
                    """, new { id, actor }, tx);
                after = (await LoadAsync(conn, tx, id, forUpdate: false))!;
                await RecordAsync(conn, tx, id, StructureActions.Confirm, proposed, after, actor, $"[confirmed directly as {elevated}]");
            }
            await tx.CommitAsync(ct);
        }
        if (after.Status == StructureStatuses.Confirmed) await PublishAsync(after.Members.Select(m => m.LoopId), ct);
        return new StructureResult(after, message);
    }

    /// <summary>Replaces a PROPOSED structure's content (type, name, start, settings, members). The editor becomes its last
    /// author, so a different person must confirm it.</summary>
    public async Task<StructureResult> EditAsync(Guid id, StructureRequest? req, string actor, CancellationToken ct)
    {
        var v = ControlStructureRules.Validate(req, DateTime.UtcNow);
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await LockAsync(conn, tx);
        var before = await LoadAsync(conn, tx, id, forUpdate: true) ?? throw NotFound(id);
        if (before.Status != StructureStatuses.Proposed)
            throw new StructureConflictException($"Only a proposed structure can be changed. This one is {before.Status.ToLowerInvariant()}: end it and propose a new one.");
        var members = await ResolveMembersAsync(conn, tx, v.Members);
        if (v.Kind == StructureKinds.Cascade)
            ControlStructureRules.EnsureCascadeFits(members, await ActiveCascadesAsync(conn, tx, v.ValidFrom, id));
        await conn.ExecuteAsync("""
            UPDATE cpm.control_structure
            SET kind = @kind, name = @name, valid_from = @from, parameters = @parameters::jsonb, note = @note, updated_by = @actor, updated_at = NOW()
            WHERE structure_id = @id
            """, new { id, kind = v.Kind, name = v.Name, from = v.ValidFrom, parameters = v.ParametersJson, note = v.Note, actor }, tx);
        await conn.ExecuteAsync("DELETE FROM cpm.control_structure_member WHERE structure_id = @id", new { id }, tx);
        await InsertMembersAsync(conn, tx, id, members);
        var after = (await LoadAsync(conn, tx, id, forUpdate: false))!;
        await RecordAsync(conn, tx, id, StructureActions.Edit, before, after, actor, v.Note);
        await tx.CommitAsync(ct);
        return new StructureResult(after);   // a proposal is not active: nothing to re-publish
    }

    /// <summary>A different person (Engineer or higher; an Admin / SuperAdmin may decide alone) confirms a proposed structure.
    /// CHG-357: a structure that is not ready is refused (409) with the plain list of what is missing.</summary>
    public async Task<StructureResult> ConfirmAsync(Guid id, string? note, string actor, IReadOnlyList<string> roles, CancellationToken ct)
    {
        var elevated = ControlStructureRules.ElevatedRole(roles);
        await EnsureSchemaAsync(ct);
        StructureView after;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await LockAsync(conn, tx);
            var before = await LoadAsync(conn, tx, id, forUpdate: true) ?? throw NotFound(id);
            ControlStructureRules.EnsureCanDecide(before.Status, before.CreatedBy, before.UpdatedBy, actor, elevated is not null, StructureActions.Confirm);
            // the members are checked again: a loop may have been retired, or another cascade confirmed, since the proposal
            var members = await ResolveMembersAsync(conn, tx, before.Members.Select(m => new StructureMember(m.LoopId, m.Role, m.OutputDrives, "{}")).ToList());
            var readiness = await ReadinessOfAsync(conn, tx, before.Kind, members.Select(m => (m.LoopId, m.Role)).ToList(), ParametersText(before.Parameters));
            ControlStructureRules.EnsureReady(before.Kind, readiness);
            await EnsureActivationFitsAsync(conn, tx, before.Kind, members, before.ValidFrom, id);
            await conn.ExecuteAsync("""
                UPDATE cpm.control_structure SET status = 'CONFIRMED', confirmed_by = @actor, confirmed_at = NOW() WHERE structure_id = @id
                """, new { id, actor }, tx);
            after = (await LoadAsync(conn, tx, id, forUpdate: false))!;
            await RecordAsync(conn, tx, id, StructureActions.Confirm, before, after, actor, DecisionNote(note, before, actor, elevated));
            await tx.CommitAsync(ct);
        }
        await PublishAsync(after.Members.Select(m => m.LoopId), ct);
        return new StructureResult(after);
    }

    /// <summary>A different person rejects a proposal: it ends without ever having been in force (valid_to = valid_from).</summary>
    public async Task<StructureResult> RejectAsync(Guid id, string? note, string actor, IReadOnlyList<string> roles, CancellationToken ct)
    {
        var elevated = ControlStructureRules.ElevatedRole(roles);
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await LockAsync(conn, tx);
        var before = await LoadAsync(conn, tx, id, forUpdate: true) ?? throw NotFound(id);
        ControlStructureRules.EnsureCanDecide(before.Status, before.CreatedBy, before.UpdatedBy, actor, elevated is not null, StructureActions.Reject);
        await conn.ExecuteAsync("""
            UPDATE cpm.control_structure SET status = 'RETIRED', valid_to = valid_from, retired_by = @actor, retired_at = NOW() WHERE structure_id = @id
            """, new { id, actor }, tx);
        var after = (await LoadAsync(conn, tx, id, forUpdate: false))!;
        await RecordAsync(conn, tx, id, StructureActions.Reject, before, after, actor, DecisionNote(note, before, actor, elevated));
        await tx.CommitAsync(ct);
        return new StructureResult(after);   // it was never active: nothing to re-publish
    }

    /// <summary>
    /// Ends a structure: valid_to = the given time (not in the future, not before the start) or now. A confirmed structure's
    /// members are re-published, so each is told it left. A proposal is withdrawn (it never was in force: valid_to = valid_from).
    /// Rows are never deleted. Owner decision Q3 (18 Dec 2026): an Engineer may end a structure alone, without a second
    /// person, because ending only returns its loops to today's standalone judging, which is the safe direction.
    /// </summary>
    public async Task<StructureResult> RetireAsync(Guid id, StructureRetireRequest? req, string actor, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var end = req?.ValidTo?.UtcDateTime is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : now;
        if (end > now + ControlStructureRules.FutureTolerance)
            throw new StructureValidationException("The end date cannot be in the future. End the structure when it stops.");
        var note = string.IsNullOrWhiteSpace(req?.Note) ? null : req!.Note!.Trim();
        if (note is { Length: > ControlStructureRules.MaxNoteLength })
            throw new StructureValidationException($"The note is longer than {ControlStructureRules.MaxNoteLength} characters.");
        await EnsureSchemaAsync(ct);
        StructureView before, after;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await LockAsync(conn, tx);
            before = await LoadAsync(conn, tx, id, forUpdate: true) ?? throw NotFound(id);
            if (before.Status == StructureStatuses.Retired) throw new StructureConflictException("This structure has already ended.");
            if (before.Status == StructureStatuses.Confirmed && end < before.ValidFrom)
                throw new StructureValidationException($"The end date is before the start ({StructureEnvelope.IsoUtc(before.ValidFrom)}).");
            await conn.ExecuteAsync("""
                UPDATE cpm.control_structure
                SET status = 'RETIRED', valid_to = CASE WHEN status = 'CONFIRMED' THEN @end ELSE valid_from END, retired_by = @actor, retired_at = NOW()
                WHERE structure_id = @id
                """, new { id, end, actor }, tx);
            after = (await LoadAsync(conn, tx, id, forUpdate: false))!;
            await RecordAsync(conn, tx, id, StructureActions.Retire, before, after, actor, note);
            await tx.CommitAsync(ct);
        }
        if (before.Status == StructureStatuses.Confirmed) await PublishAsync(before.Members.Select(m => m.LoopId), ct);
        return new StructureResult(after);
    }

    // ── normal mode (loop_registry.normal_mode) ──────────────────────────────

    public sealed record NormalModeView(string LoopId, string? NormalMode);

    public async Task<NormalModeView?> GetNormalModeAsync(string loopId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        var row = await conn.QueryFirstOrDefaultAsync<(string LoopId, string? NormalMode)>(
            "SELECT loop_id, normal_mode FROM cpm.loop_registry WHERE lower(loop_id) = lower(@loopId)", new { loopId });
        return row.LoopId is null ? null : new NormalModeView(row.LoopId, row.NormalMode);
    }

    /// <summary>Sets (or with null clears: today's rule) the mode a loop normally runs in, then re-publishes the loop.</summary>
    public async Task<NormalModeView?> SetNormalModeAsync(string loopId, string? mode, CancellationToken ct)
    {
        var value = string.IsNullOrWhiteSpace(mode) ? null : mode.Trim().ToUpperInvariant();
        if (value is not null && !NormalModes.All.Contains(value))
            throw new StructureValidationException($"Normal mode must be one of {string.Join(", ", NormalModes.All)}, or empty for the usual rule.");
        await EnsureSchemaAsync(ct);
        string stored;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        {
            var row = await conn.QueryFirstOrDefaultAsync<(string LoopId, bool IsActive)>(
                "SELECT loop_id, is_active FROM cpm.loop_registry WHERE lower(loop_id) = lower(@loopId)", new { loopId });
            if (row.LoopId is null) return null;
            if (!row.IsActive) throw new StructureConflictException($"Loop '{row.LoopId}' is retired. Restore the loop first.");
            stored = row.LoopId;
            await conn.ExecuteAsync("UPDATE cpm.loop_registry SET normal_mode = @value, updated_at = NOW() WHERE loop_id = @stored", new { value, stored });
        }
        await PublishAsync(new[] { stored }, ct);
        return new NormalModeView(stored, value);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static async Task InsertMembersAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, IReadOnlyList<StructureMember> members)
    {
        foreach (var m in members)
            await conn.ExecuteAsync("""
                INSERT INTO cpm.control_structure_member (structure_id, loop_id, role, output_drives, parameters)
                VALUES (@id, @loopId, @role, @drives, @parameters::jsonb)
                """, new { id, loopId = m.LoopId, role = m.Role, drives = m.OutputDrives, parameters = m.ParametersJson }, tx);
    }

    /// <summary>An Admin deciding on their own proposal is recorded as deciding alone, as Gate Configuration does.</summary>
    private static string? DecisionNote(string? note, StructureView s, string actor, string? elevated)
    {
        var trimmed = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (trimmed is { Length: > ControlStructureRules.MaxNoteLength }) trimmed = trimmed[..ControlStructureRules.MaxNoteLength];
        var alone = elevated is not null && (string.Equals(s.CreatedBy, actor, StringComparison.OrdinalIgnoreCase) || string.Equals(s.UpdatedBy, actor, StringComparison.OrdinalIgnoreCase));
        return alone ? $"[decided alone as {elevated}]" + (trimmed is null ? "" : " " + trimmed) : trimmed;
    }

    private static StructureNotFoundException NotFound(Guid id) => new($"No structure {id}.");
}
