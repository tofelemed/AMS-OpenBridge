using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Instruments;
using Traverse.CplmApi.Services.Structures;

namespace Traverse.CplmApi.Controllers;

/// <summary>
/// Loop types H1 (CHG-280..285, docs/next-release/loop-types-h1-design.md): the instrument catalogue, the CSV import, the
/// loop signal → device links, suggestions, the dropdown and the coverage list. Reading needs analytics.view. Every change
/// needs cpm.manage AND the Admin or SuperAdmin role (decided directly, no second person; open question O-1). Errors carry
/// a plain sentence the screen shows as it is. H2 (CHG-305): every link change re-publishes cplm.loop.binding; what the engine
/// does with it is set by the watch-only switch (CpmInstrumentHealthModeController).
/// </summary>
[ApiController]
[Route("api/v1/cpm/instruments")]
[Authorize]
public sealed class CpmInstrumentsController : ControllerBase
{
    public const int MaxImportBytes = 5 * 1024 * 1024;
    private readonly InstrumentCatalogueStore _catalogue;
    private readonly InstrumentLinkStore _links;
    private readonly ICplmAuditEmitter _audit;
    private readonly IInstrumentBindingPublisher? _bindings;
    private readonly ILogger<CpmInstrumentsController>? _logger;

    public CpmInstrumentsController(InstrumentCatalogueStore catalogue, InstrumentLinkStore links, ICplmAuditEmitter audit,
        IInstrumentBindingPublisher? bindings = null, ILogger<CpmInstrumentsController>? logger = null)
    {
        _catalogue = catalogue; _links = links; _audit = audit; _bindings = bindings; _logger = logger;
    }

    /// <summary>CHG-305 (H2): a link change re-publishes the loop's cplm.loop.binding and its cascade partners' (whose
    /// dependencies name it). Never fails the saved change.</summary>
    private Task PublishAsync(string loopId, CancellationToken ct) =>
        _bindings.TryPublishAsync(new[] { loopId }, withPartners: true,
            (ILogger?)_logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, ct);

    private string Actor() => User.FindFirst("preferred_username")?.Value ?? User.Identity?.Name ?? "unknown";
    private IEnumerable<string> Roles() => User.Claims.Where(c => c.Type == "role" || c.Type == System.Security.Claims.ClaimTypes.Role)
        .SelectMany(c => c.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>All devices with state and links. Filters: area, unit, state (OK, F, C, S, M, NO_COMM, NOT_CHECKED), type, linked, q.</summary>
    [HttpGet]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> List([FromQuery] string? area, [FromQuery] string? unit, [FromQuery] string? state, [FromQuery] string? type,
        [FromQuery] bool? linked, [FromQuery] string? q, [FromQuery] int limit = 200, [FromQuery] int offset = 0, CancellationToken ct = default) =>
        Run(async () =>
        {
            var (total, items) = await _catalogue.ListAsync(new InstrumentListQuery(area, unit, state, type, linked, q, limit, offset), ct);
            return Ok(new { total, count = items.Count, offset, instruments = items });
        });

    [HttpGet("{tag}")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> Get(string tag, CancellationToken ct) =>
        Run(async () => await _catalogue.GetAsync(tag, ct) is { } d
            ? Ok(new { device = d.Item, links = d.AllLinks })
            : NotFound(Error("NOT_FOUND", $"Device '{tag}' is not in the instrument list.")));

    /// <summary>Changes to the device's catalogue entry (imports), newest first.</summary>
    [HttpGet("{tag}/history")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> History(string tag, CancellationToken ct) =>
        Run(async () => await _catalogue.HistoryAsync(tag, ct) is { } h
            ? Ok(new { tag = TagKey.Normalize(tag), count = h.Count, history = h })
            : NotFound(Error("NOT_FOUND", $"Device '{tag}' is not in the instrument list.")));

    /// <summary>The PRM rows received for the tag (also for a tag that is not in the list), newest first.</summary>
    [HttpGet("{tag}/health-history")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> HealthHistory(string tag, [FromQuery] int limit = 100, CancellationToken ct = default) =>
        Run(async () =>
        {
            var rows = await _catalogue.PrmHistoryAsync(tag, limit, ct);
            return Ok(new { tag = TagKey.Normalize(tag), count = rows.Count, rows });
        });

    /// <summary>Dry run of the Instrumental device export (CSV body or a multipart "file"): changes nothing.</summary>
    [HttpPost("import/dry-run")]
    [Authorize(Policy = "cpm.manage")]
    [RequestSizeLimit(MaxImportBytes)]
    public Task<IActionResult> DryRun(CancellationToken ct) =>
        Run(async () =>
        {
            var (csv, _) = await ReadFileAsync(ct);
            return Ok(new ImportResult(null, false, await _catalogue.DryRunAsync(csv, ct)));
        });

    /// <summary>Apply the export: the same classification as the dry run, stored in one transaction. Nothing is deleted.</summary>
    [HttpPost("import/apply")]
    [Authorize(Policy = "cpm.manage")]
    [RequestSizeLimit(MaxImportBytes)]
    public Task<IActionResult> Apply(CancellationToken ct) =>
        Run(async () =>
        {
            EnsureElevated();
            var (csv, name) = await ReadFileAsync(ct);
            var r = await _catalogue.ApplyAsync(csv, name, Actor(), ct);
            _audit.Emit("CPM_INSTRUMENTS_IMPORTED", Actor(), "CpmInstrumentImport", r.ImportId.ToString()!, new { name, r.Plan.Counts });
            return Ok(r);
        });

    /// <summary>Active loops without a device, devices never reported, tags PRM sends that are not in the list.</summary>
    [HttpGet("coverage")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> Coverage(CancellationToken ct) => Run(async () => Ok(await _links.CoverageAsync(ct)));

    [HttpGet("unknown-tags")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> UnknownTags(CancellationToken ct) =>
        Run(async () =>
        {
            var c = await _links.CoverageAsync(ct);
            return Ok(new { count = c.UnknownTags.Count, tags = c.UnknownTags });
        });

    /// <summary>The device dropdown for a loop signal: fitting devices, not decommissioned, suggested first.</summary>
    [HttpGet("options")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> Options([FromQuery] string? loopId, [FromQuery] string? signalRole, [FromQuery] string? kind,
        [FromQuery] string? q, [FromQuery] int limit = 50, CancellationToken ct = default) =>
        Run(async () =>
        {
            var role = string.IsNullOrWhiteSpace(signalRole) ? "PV" : signalRole.Trim().ToUpperInvariant();
            var k = string.IsNullOrWhiteSpace(kind) ? (role == "VP" ? LinkKinds.ValvePositioner : LinkKinds.Primary) : kind.Trim().ToUpperInvariant();
            var rows = await _links.OptionsAsync(loopId, role, k, q, limit, ct);
            return Ok(new { signalRole = role, kind = k, count = rows.Count, devices = rows });
        });

    [HttpGet("loops/{loopId}/links")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> LoopLinks(string loopId, [FromQuery] bool includeEnded = false, CancellationToken ct = default) =>
        Run(async () => await _links.ForLoopAsync(loopId, includeEnded, ct) is { } l
            ? Ok(new { loopId, count = l.Count, links = l })
            : NotFound(Error("NOT_FOUND", $"Loop '{loopId}' is not registered.")));

    [HttpGet("loops/{loopId}/suggestions")]
    [Authorize(Policy = "analytics.view")]
    public Task<IActionResult> Suggestions(string loopId, CancellationToken ct) =>
        Run(async () => await _links.SuggestionsAsync(loopId, ct) is { } s
            ? Ok(new { loopId, count = s.Count, suggestions = s })
            : NotFound(Error("NOT_FOUND", $"Loop '{loopId}' is not registered.")));

    /// <summary>Link a device to a loop signal (a confirmed suggestion sends fromSuggestion = true).</summary>
    [HttpPost("loops/{loopId}/links")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> CreateLink(string loopId, [FromBody] CreateLinkRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            EnsureElevated();
            var r = await _links.CreateAsync(loopId, req, Actor(), ct);
            _audit.Emit("CPM_INSTRUMENT_LINKED", Actor(), "CpmInstrumentLink", r.Link.LinkId.ToString(),
                new { r.Link.LoopId, r.Link.SignalRole, r.Link.TagKey, r.Link.LinkKind, r.Link.ValidFrom, replaced = r.Ended?.TagKey });
            await PublishAsync(r.Link.LoopId, ct);
            return StatusCode(StatusCodes.Status201Created, r);
        });

    /// <summary>End a link (now or a given past time). The row stays as history.</summary>
    [HttpPost("links/{linkId:guid}/end")]
    [Authorize(Policy = "cpm.manage")]
    public Task<IActionResult> EndLink(Guid linkId, [FromBody] EndLinkRequest? req, CancellationToken ct) =>
        Run(async () =>
        {
            EnsureElevated();
            var l = await _links.EndAsync(linkId, req, Actor(), ct);
            _audit.Emit("CPM_INSTRUMENT_LINK_ENDED", Actor(), "CpmInstrumentLink", l.LinkId.ToString(),
                new { l.LoopId, l.SignalRole, l.TagKey, l.LinkKind, l.ValidTo });
            await PublishAsync(l.LoopId, ct);
            return Ok(l);
        });

    private void EnsureElevated()
    {
        if (ControlStructureRules.ElevatedRole(Roles()) is null)
            throw new ForbiddenInstrumentChange("Only an Admin or SuperAdmin can change the instrument list and links.");
    }

    private async Task<(string Csv, string? Name)> ReadFileAsync(CancellationToken ct)
    {
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault()
                ?? throw new InstrumentValidationException("Choose the CSV file to import.");
            using var reader = new StreamReader(file.OpenReadStream());
            return (await reader.ReadToEndAsync(ct), file.FileName);
        }
        using var body = new StreamReader(Request.Body);
        var text = await body.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(text)) throw new InstrumentValidationException("Choose the CSV file to import.");
        return (text, Request.Headers["X-File-Name"].FirstOrDefault());
    }

    private sealed class ForbiddenInstrumentChange : Exception
    {
        public ForbiddenInstrumentChange(string message) : base(message) { }
    }

    private static object Error(string code, string message) => new { error = code, message };

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (InstrumentValidationException ex) { return UnprocessableEntity(Error("INSTRUMENT_INVALID", ex.Message)); }
        catch (InstrumentConflictException ex) { return Conflict(Error("INSTRUMENT_CONFLICT", ex.Message)); }
        catch (InstrumentNotFoundException ex) { return NotFound(Error("NOT_FOUND", ex.Message)); }
        catch (ForbiddenInstrumentChange ex) { return StatusCode(StatusCodes.Status403Forbidden, Error("INSTRUMENT_FORBIDDEN", ex.Message)); }
    }
}
