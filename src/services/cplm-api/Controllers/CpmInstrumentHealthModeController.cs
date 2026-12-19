using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Instruments;
using Traverse.CplmApi.Services.Structures;

namespace Traverse.CplmApi.Controllers;

/// <summary>
/// Loop types H2 (CHG-304, CHG-305, CHG-307): instrument health in the engine. The watch-only switch (site mode + unit
/// overrides, WATCH by default, ENFORCE after 14 days of watching), the per-window health effects for the watch review, the
/// binding republish (plant step after the swap) and the engine reseed (plant step after a fresh Flink start). Reading needs
/// analytics.view; every change needs cpm.manage AND the Admin or SuperAdmin role (owner decision O-1) and is audited.
/// The literal paths here win over CpmInstrumentsController's {tag} routes.
/// </summary>
[ApiController]
[Route("api/v1/cpm/instruments")]
[Authorize]
public sealed class CpmInstrumentHealthModeController : ControllerBase
{
    private readonly HealthModeStore _modes;
    private readonly IInstrumentBindingPublisher _bindings;
    private readonly EngineReseedService _reseed;
    private readonly Npgsql.NpgsqlDataSource _db;
    private readonly ICplmAuditEmitter _audit;
    private readonly ILogger<CpmInstrumentHealthModeController> _logger;

    public CpmInstrumentHealthModeController(HealthModeStore modes, IInstrumentBindingPublisher bindings, EngineReseedService reseed,
        [FromKeyedServices("cplm")] Npgsql.NpgsqlDataSource db, ICplmAuditEmitter audit, ILogger<CpmInstrumentHealthModeController> logger)
    {
        _modes = modes; _bindings = bindings; _reseed = reseed; _db = db; _audit = audit; _logger = logger;
    }

    private string Actor() => User.FindFirst("preferred_username")?.Value ?? User.Identity?.Name ?? "unknown";
    private IEnumerable<string> Roles() => User.Claims.Where(c => c.Type == "role" || c.Type == System.Security.Claims.ClaimTypes.Role)
        .SelectMany(c => c.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>The site mode, each unit's override and effective mode, and how long each has been watched.</summary>
    [HttpGet("health-mode")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> GetMode(CancellationToken ct) =>
        Run(async () =>
        {
            var o = await _modes.OverviewAsync(DateTime.UtcNow, ct);
            return Ok(new { site = o.Site, units = o.Units, @default = o.Default });
        });

    /// <summary>Switch the site or one unit between WATCH and ENFORCE (unit: mode null clears the override).</summary>
    [HttpPut("health-mode")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> SetMode([FromBody] HealthModeRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            EnsureElevated("Only an Admin or SuperAdmin can switch instrument health on or off.");
            var r = await _modes.SetAsync(req, Actor(), DateTime.UtcNow, ct);
            var republished = 0;
            if (r.Changed)
            {
                _audit.Emit("CPM_INSTRUMENT_HEALTH_MODE_CHANGED", Actor(), "CpmInstrumentHealthMode", r.Unit ?? HealthModeRules.SiteKey,
                    new { r.Scope, r.Unit, r.Mode, r.Effective, req!.Note, acknowledgeShortWatch = req.AcknowledgeShortWatch == true, r.HistoryId });
                try
                {
                    republished = r.Scope == HealthModeRules.Unit
                        ? await _bindings.PublishUnitAsync(r.Unit!, ct)
                        : await _bindings.PublishAllAsync(ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // the switch is saved; POST republish-bindings resends it
                    _logger.LogWarning(ex, "Health mode saved; publishing the bindings of the affected loops failed");
                }
            }
            return Ok(new { scope = r.Scope, unit = r.Unit, mode = r.Mode, effective = r.Effective, changed = r.Changed, republished });
        });

    [HttpGet("health-mode/history")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> ModeHistory([FromQuery] int limit = 100, CancellationToken ct = default) =>
        Run(async () =>
        {
            var rows = await _modes.HistoryAsync(limit, ct);
            return Ok(new
            {
                count = rows.Count,
                history = rows.Select(h => new
                {
                    h.Id, scope = h.ScopeKind, unit = h.ScopeKind == HealthModeRules.Unit ? h.ScopeKey : null, h.ModeFrom, h.ModeTo,
                    h.ChangedBy, h.ChangedAt, h.Note, h.AcknowledgedShortWatch,
                }),
            });
        });

    /// <summary>Per loop window: what instrument health changed (or would change, in WATCH), newest first, with a summary.</summary>
    [HttpGet("health-effects")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> Effects([FromQuery] string? loopId, [FromQuery] string? unit, [FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery] bool? applied, [FromQuery] int limit = 100, [FromQuery] int offset = 0,
        [FromQuery] string? site = null, [FromQuery] string? area = null, [FromQuery] string? effect = null,   // CHG-375
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var page = await HealthEffectSql.QueryAsync(_db, new HealthEffectQuery(loopId, unit, from?.ToUniversalTime(), to?.ToUniversalTime(),
                applied, limit, offset, site, area, effect), ct);
            return Ok(new { total = page.Total, items = page.Items, summary = page.Summary });
        });

    /// <summary>Re-sends cplm.loop.binding for every loop with a link, their partners and every loop of the old binding list.</summary>
    [HttpPost("republish-bindings")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> Republish(CancellationToken ct) =>
        Run(async () =>
        {
            EnsureElevated("Only an Admin or SuperAdmin can resend the instrument links to the engine.");
            var loops = await _bindings.PublishAllAsync(ct);
            _audit.Emit("CPM_INSTRUMENT_BINDINGS_REPUBLISHED", Actor(), "CpmInstrumentBinding", "*", new { loops });
            return Ok(new { loops });
        });

    /// <summary>Re-sends every device's last PRM state to the engine (after a fresh Flink start). CPA stores nothing for it.</summary>
    [HttpPost("reseed-engine")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> Reseed(CancellationToken ct) =>
        Run(async () =>
        {
            EnsureElevated("Only an Admin or SuperAdmin can resend the device states to the engine.");
            var r = await _reseed.ReseedAsync(DateTimeOffset.UtcNow, ct);
            _audit.Emit("CPM_INSTRUMENT_ENGINE_RESEEDED", Actor(), "CpmInstrumentState", "*", new { r.Devices, r.Records, r.Delivered });
            return Ok(new { devices = r.Devices, records = r.Records, delivered = r.Delivered });
        });

    private void EnsureElevated(string sentence)
    {
        if (ControlStructureRules.ElevatedRole(Roles()) is null) throw new Forbidden(sentence);
    }

    private sealed class Forbidden : Exception
    {
        public Forbidden(string message) : base(message) { }
    }

    private static object Error(string code, string message) => new { error = code, message };

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (InstrumentValidationException ex) { return UnprocessableEntity(Error("INSTRUMENT_INVALID", ex.Message)); }
        catch (InstrumentConflictException ex) { return Conflict(Error("INSTRUMENT_CONFLICT", ex.Message)); }
        catch (InstrumentNotFoundException ex) { return NotFound(Error("NOT_FOUND", ex.Message)); }
        catch (Forbidden ex) { return StatusCode(StatusCodes.Status403Forbidden, Error("INSTRUMENT_FORBIDDEN", ex.Message)); }
    }
}
