using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Traverse.CplmApi.Services;

namespace Traverse.CplmApi.Controllers;

/// <summary>
/// v2.5 Task 1H.3 (spec v6 §4.2): the effective-dated PRIMARY Instrumental device bindings per signal role. Read only since
/// loop types H2 (CHG-305): the write moved to the instrument links.
/// </summary>
[ApiController]
[Route("api/v1/cpm/loops/{loopId}/instrument-bindings")]
public sealed class CpmContextController : ControllerBase
{
    private readonly IInstrumentBindingService _bindings;

    public CpmContextController(IInstrumentBindingService bindings) => _bindings = bindings;

    /// <summary>The binding history; with <c>at</c>, the binding in force per role at that instant (NR-041).</summary>
    [HttpGet]
    [Authorize(Policy = "analytics.view")]
    public async Task<IActionResult> List(string loopId, [FromQuery] DateTime? at, CancellationToken ct)
    {
        var history = await _bindings.ListAsync(loopId, ct);
        if (at is null) return Ok(new { loopId, count = history.Count, bindings = history });
        var instant = at.Value.ToUniversalTime();
        var effective = new[] { "PV", "SP", "OP", "VP", "MODE" }
            .Select(role => new { role, binding = BindingResolution.AsOf(history, role, instant) })
            .Where(x => x.binding is not null)
            .ToList();
        return Ok(new { loopId, at = instant, count = effective.Count, effective });
    }

    public const string GoneMessage =
        "Devices are now linked on the instrument list: use POST /api/v1/cpm/instruments/loops/{0}/links. This older binding list is kept for history only.";

    /// <summary>
    /// CHG-305 (loop types H2, owner decision O-6): retired. Links live in cpm.instrument_link and reach the engine through the
    /// binding projection; this answers 410 Gone with the new address. The history above stays readable.
    /// </summary>
    [HttpPost]
    [Authorize(Policy = "cpm.context.manage")]
    public IActionResult Create(string loopId) =>
        StatusCode(StatusCodes.Status410Gone, new { error = "GONE", message = string.Format(GoneMessage, loopId) });
}
