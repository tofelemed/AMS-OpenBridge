using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Structures;

namespace Traverse.CplmApi.Controllers;

/// <summary>
/// Loop types Phase 1 (docs/next-release/loop-types-phase1-design.md): control structures (cascade, ratio, split range,
/// override, feedforward) and a loop's normal mode. Reading needs analytics.view; every change needs cpm.manage (Engineer
/// and higher). An Engineer proposes, a different person confirms or rejects; an Admin / SuperAdmin decides alone. CHG-357
/// (loop types Phase 5): any kind can be confirmed once it is ready (its signals and settings are there; a cascade always
/// is). Errors carry a plain sentence the screen shows as it is.
/// </summary>
[ApiController]
[Route("api/v1/cpm")]
[Authorize]
public sealed class CpmStructuresController : ControllerBase
{
    private readonly ControlStructureStore _store;
    private readonly ICplmAuditEmitter _audit;
    private readonly CascadePairStore _pairs;

    public CpmStructuresController(ControlStructureStore store, ICplmAuditEmitter audit, CascadePairStore pairs)
    {
        _store = store; _audit = audit; _pairs = pairs;
    }

    // identity comes from the principal the edge-trust handler built (TraverseAuth maps the gateway's X-Auth-* headers to claims)
    private string Actor() => User.FindFirst("preferred_username")?.Value ?? User.Identity?.Name ?? "unknown";
    private IReadOnlyList<string> Roles() => User.Claims.Where(c => c.Type == "role" || c.Type == System.Security.Claims.ClaimTypes.Role)
        .SelectMany(c => c.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Structures, newest first (at most 500), filtered by member loop, status and type.</summary>
    [HttpGet("structures")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> List([FromQuery] string? loopId, [FromQuery] string? status, [FromQuery] string? kind, CancellationToken ct) =>
        Run(async () =>
        {
            var rows = await _store.ListAsync(loopId, status, kind, ct);
            return Ok(new { count = rows.Count, structures = rows });
        });

    /// <summary>
    /// Loop types Phase 2 (CHG-272): the per-role default settings and pair thresholds (contracts/loop-roles/v1.json), read-only.
    /// ?role=CASCADE/SLAVE answers the same document with only that role under "roles"; an unknown role is 404.
    /// </summary>
    [HttpGet("structures/role-defaults")]
    [Authorize(Policy = "analytics.view")]
    public IActionResult RoleDefaultSettings([FromQuery] string? role)
    {
        if (role is null) return Content(RoleDefaults.RawJson, "application/json");
        return RoleDefaults.Find(role) is { } r
            ? Content(RoleDefaults.JsonForRole(r), "application/json")
            : NotFound(Error("NOT_FOUND", $"No default settings for the role '{role.Trim()}'."));
    }

    /// <summary>
    /// CHG-358 (loop types Phase 5): the extra signals a structure may need (contract member_signals) and the known structure
    /// settings per kind (contract settings), read-only: {signals: [...], settings: {KIND: {key: meaning}}}.
    /// </summary>
    [HttpGet("structures/member-signals")]
    [Authorize(Policy = "analytics.view")]
    public IActionResult MemberSignalCatalogue() => Content(MemberSignals.ViewJson(), "application/json");

    /// <summary>CHG-358: can this structure be confirmed? {structureId, kind, status, ready, items}.</summary>
    [HttpGet("structures/{id:guid}/readiness")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> Readiness(Guid id, CancellationToken ct) =>
        Run(async () => await _store.ReadinessAsync(id, ct) is { } r
            ? Ok(StructureReadinessView.Of(r.Structure, r.Readiness))
            : NotFound(Error("NOT_FOUND", $"No structure {id}.")));

    /// <summary>CHG-358: the readiness of a draft (the same body as a new structure; nothing is saved): {kind, ready, items}.
    /// A request a save would refuse gets the same answer as the save.</summary>
    [HttpPost("structures/readiness")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> DraftReadiness([FromBody] StructureRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            var (kind, readiness) = await _store.DraftReadinessAsync(req, ct);
            return Ok(DraftReadinessView.Of(kind, readiness));
        });

    [HttpGet("structures/{id:guid}")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> Get(Guid id, CancellationToken ct) =>
        Run(async () => await _store.GetAsync(id, ct) is { } s ? Ok(s) : NotFound(Error("NOT_FOUND", $"No structure {id}.")));

    [HttpGet("structures/{id:guid}/history")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Run(async () => await _store.HistoryAsync(id, ct) is { } h
            ? Ok(new { structureId = id, count = h.Count, history = h })
            : NotFound(Error("NOT_FOUND", $"No structure {id}.")));

    /// <summary>
    /// Loop types Phase 3 (CHG-293): the cascade's model-based speed ratio records from the Response job, newest first
    /// (?limit 1..200, default 20). A known structure without a record answers latest null and an empty history.
    /// </summary>
    [HttpGet("structures/{id:guid}/response")]
    [Authorize(Policy = "analytics.view")]
    public async Task<IActionResult> CascadeResponse(Guid id, [FromQuery] int? limit, CancellationToken ct) =>
        await _pairs.HistoryAsync(id, CascadePairView.ClampLimit(limit), ct) is { } records
            ? Content(CascadePairView.ResponseJson(id, records), "application/json")
            : NotFound(Error("NOT_FOUND", $"No structure {id}."));

    /// <summary>Propose a structure (an Admin / SuperAdmin saving a ready structure confirms it at once; CHG-357).</summary>
    [HttpPost("structures")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> Create([FromBody] StructureRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            var r = await _store.CreateAsync(req, Actor(), Roles(), ct);
            Audit("CPM_STRUCTURE_PROPOSED", r.Structure);
            if (r.Structure.Status == StructureStatuses.Confirmed) Audit("CPM_STRUCTURE_CONFIRMED", r.Structure);
            return StatusCode(StatusCodes.Status201Created, r);
        });

    /// <summary>Change a proposal (only while PROPOSED); the whole proposal is replaced.</summary>
    [HttpPut("structures/{id:guid}")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> Edit(Guid id, [FromBody] StructureRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            var r = await _store.EditAsync(id, req, Actor(), ct);
            Audit("CPM_STRUCTURE_EDITED", r.Structure);
            return Ok(r);
        });

    [HttpPost("structures/{id:guid}/confirm")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> Confirm(Guid id, [FromBody] StructureDecisionRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            var r = await _store.ConfirmAsync(id, req?.Note, Actor(), Roles(), ct);
            Audit("CPM_STRUCTURE_CONFIRMED", r.Structure);
            return Ok(r);
        });

    [HttpPost("structures/{id:guid}/reject")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> Reject(Guid id, [FromBody] StructureDecisionRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            var r = await _store.RejectAsync(id, req?.Note, Actor(), Roles(), ct);
            Audit("CPM_STRUCTURE_REJECTED", r.Structure);
            return Ok(r);
        });

    /// <summary>End a structure (valid_to = now or a given past time); a proposal is withdrawn. Rows are never deleted.</summary>
    [HttpPost("structures/{id:guid}/retire")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> Retire(Guid id, [FromBody] StructureRetireRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            var r = await _store.RetireAsync(id, req, Actor(), ct);
            Audit("CPM_STRUCTURE_RETIRED", r.Structure);
            return Ok(r);
        });

    /// <summary>The mode the loop normally runs in (AUT, CAS, RCAS, MAN); null = the usual rule.</summary>
    [HttpGet("loops/{loopId}/normal-mode")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> GetNormalMode(string loopId, CancellationToken ct) =>
        Run(async () => await _store.GetNormalModeAsync(loopId, ct) is { } v ? Ok(v) : NotFound(Error("NOT_FOUND", $"Loop '{loopId}' is not registered.")));

    [HttpPut("loops/{loopId}/normal-mode")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> SetNormalMode(string loopId, [FromBody] NormalModeRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            var v = await _store.SetNormalModeAsync(loopId, req?.NormalMode, ct);
            if (v is null) return NotFound(Error("NOT_FOUND", $"Loop '{loopId}' is not registered."));
            _audit.Emit("CPM_LOOP_NORMAL_MODE_SET", Actor(), "CpmLoop", v.LoopId, new { v.NormalMode });
            return Ok(v);
        });

    /// <summary>CHG-420 (SME review R02 D10): when the loop's normal mode is required (ALWAYS / EXCEPT_MODES); Kind null = not declared.</summary>
    [HttpGet("loops/{loopId}/required-duty")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> GetRequiredDuty(string loopId, CancellationToken ct) =>
        Run(async () => await _store.GetRequiredDutyAsync(loopId, ct) is { } v ? Ok(v) : NotFound(Error("NOT_FOUND", $"Loop '{loopId}' is not registered.")));

    [HttpPut("loops/{loopId}/required-duty")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> SetRequiredDuty(string loopId, [FromBody] RequiredDutyRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            var v = await _store.SetRequiredDutyAsync(loopId, req, ct);
            if (v is null) return NotFound(Error("NOT_FOUND", $"Loop '{loopId}' is not registered."));
            _audit.Emit("CPM_LOOP_REQUIRED_DUTY_SET", Actor(), "CpmLoop", v.LoopId, new { v.Kind, v.ExceptModes });
            return Ok(v);
        });

    /// <summary>CHG-415 (SME review R02 13 / 18): the loop's measurement kind and operation class (DIRECT / CONTINUOUS = not declared).</summary>
    [HttpGet("loops/{loopId}/loop-class")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> GetLoopClass(string loopId, CancellationToken ct) =>
        Run(async () => await _store.GetLoopClassAsync(loopId, ct) is { } v ? Ok(v) : NotFound(Error("NOT_FOUND", $"Loop '{loopId}' is not registered.")));

    [HttpPut("loops/{loopId}/loop-class")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> SetLoopClass(string loopId, [FromBody] LoopClassRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            var v = await _store.SetLoopClassAsync(loopId, req, ct);
            if (v is null) return NotFound(Error("NOT_FOUND", $"Loop '{loopId}' is not registered."));
            _audit.Emit("CPM_LOOP_CLASS_SET", Actor(), "CpmLoop", v.LoopId, new { v.MeasurementKind, v.OperationClass });
            return Ok(v);
        });

    private void Audit(string eventType, StructureView s) =>
        _audit.Emit(eventType, Actor(), "CpmControlStructure", s.StructureId.ToString(),
            new { s.Kind, s.Name, s.Status, members = s.Members.Select(m => new { m.LoopId, m.Role, m.OutputDrives }) });

    private static object Error(string code, string message) => new { error = code, message };

    /// <summary>The store's plain-language refusals as HTTP answers.</summary>
    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (StructureValidationException ex) { return UnprocessableEntity(Error("STRUCTURE_INVALID", ex.Message)); }
        catch (StructureConflictException ex) { return Conflict(Error("STRUCTURE_CONFLICT", ex.Message)); }
        catch (StructureForbiddenException ex) { return StatusCode(StatusCodes.Status403Forbidden, Error("STRUCTURE_FORBIDDEN", ex.Message)); }
        catch (StructureNotFoundException ex) { return NotFound(Error("NOT_FOUND", ex.Message)); }
    }
}
