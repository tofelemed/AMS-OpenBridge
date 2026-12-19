// CHG-420 (SME review R02 15.2 / D10, item M5): a loop's required duty for its normal mode - when the plant says the loop must be
// in its normal mode. Stored as cpm.loop_registry.required_duty (JSONB, NULL = not declared) and published on the loop's
// cplm.loop.structure value as "requiredDuty"; the engine then judges closed-when-required over the required-and-known time.
// While it is not declared (plant item D10 pending) the engine and the KPIs show the known mode time only, never a verdict.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Structures;

/// <summary>PUT body: Kind ALWAYS / EXCEPT_MODES (with ExceptModes); a blank Kind clears the declaration.</summary>
public sealed record RequiredDutyRequest(string? Kind, IReadOnlyList<string>? ExceptModes);

/// <summary>GET / PUT answer: Kind null = not declared.</summary>
public sealed record RequiredDutyView(string LoopId, string? Kind, IReadOnlyList<string>? ExceptModes);

public static class RequiredDuties
{
    public const string Always = "ALWAYS", ExceptModes = "EXCEPT_MODES";
    public static readonly string[] Kinds = { Always, ExceptModes };
    /// <summary>The CENTUM mode words an approved exception may name (the engine's CompoundMode words).</summary>
    public static readonly string[] Modes = { "OS", "IMAN", "TRK", "MAN", "AUT", "CAS", "PRD", "RCAS", "ROUT", "SUP" };

    /// <summary>The stored JSON of a request (null = clear); throws StructureValidationException on a bad request.</summary>
    public static string? ToJson(RequiredDutyRequest? req)
    {
        var kind = req?.Kind?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(kind)) return null;
        if (!Kinds.Contains(kind))
            throw new StructureValidationException($"Required duty must be one of {string.Join(", ", Kinds)}, or empty when not declared.");
        if (kind == Always)
        {
            if (req!.ExceptModes is { Count: > 0 })
                throw new StructureValidationException("A duty of ALWAYS has no exceptions; use EXCEPT_MODES to list approved modes.");
            return new JsonObject { ["kind"] = Always }.ToJsonString();
        }
        var modes = (req!.ExceptModes ?? Array.Empty<string>())
            .Select(m => m?.Trim().ToUpperInvariant() ?? "").Where(m => m.Length > 0).Distinct().ToList();
        if (modes.Count == 0)
            throw new StructureValidationException("EXCEPT_MODES needs at least one approved mode (e.g. AUT for an approved direct start-up).");
        if (modes.FirstOrDefault(m => !Modes.Contains(m)) is { } bad)
            throw new StructureValidationException($"Mode '{bad}' is not one of {string.Join(", ", Modes)}.");
        return new JsonObject { ["kind"] = ExceptModes, ["exceptModes"] = new JsonArray(modes.Select(m => (JsonNode)m!).ToArray()) }.ToJsonString();
    }

    /// <summary>The view of a stored value (null or unreadable = not declared).</summary>
    public static RequiredDutyView View(string loopId, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new RequiredDutyView(loopId, null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var kind = r.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            var modes = r.TryGetProperty("exceptModes", out var m) && m.ValueKind == JsonValueKind.Array
                ? m.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                : null;
            return Kinds.Contains(kind) ? new RequiredDutyView(loopId, kind, modes) : new RequiredDutyView(loopId, null, null);
        }
        catch (JsonException) { return new RequiredDutyView(loopId, null, null); }
    }
}
