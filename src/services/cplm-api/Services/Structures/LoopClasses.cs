// CHG-415 (SME review R02 13 / 18, item L5, #42): a loop's declared measurement kind and operation class - the configurations
// this release does not calculate. Stored as cpm.loop_registry.loop_class (JSONB, NULL = nothing declared = a direct PV on a
// continuous loop) and published on the loop's cplm.loop.structure value as "measurementKind" / "operationClass", only when
// not the default. The engine then marks the checks that depend on that PV / class NOT_SUPPORTED with the reason and makes no
// verdict for the loop (EXCLUDED_NOT_SUPPORTED), never a value or a 0. The real voted / median / compensated PV calculation is
// deferred to a later release (owner, 19 Dec); a multi-stage cascade is declared on its CASCADE structures (cascadeLevels).
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Structures;

/// <summary>PUT body: blank or the default word = not declared (the key is cleared).</summary>
public sealed record LoopClassRequest(string? MeasurementKind, string? OperationClass);

/// <summary>GET / PUT answer: always the effective words (DIRECT / CONTINUOUS when nothing is declared).</summary>
public sealed record LoopClassView(string LoopId, string MeasurementKind, string OperationClass);

public static class LoopClasses
{
    public const string MeasurementKindKey = "measurementKind", OperationClassKey = "operationClass";
    public const string Direct = "DIRECT", Continuous = "CONTINUOUS";

    /// <summary>DIRECT (default): one transmitter. The others are calculated PVs the engine does not calculate yet.</summary>
    public static readonly string[] MeasurementKinds = { Direct, "VOTED_2OO3", "MEDIAN_SELECTED", "COMPENSATED" };

    /// <summary>CONTINUOUS (default). BATCH_RECIPE: phase / ramp / soak targets, not supported yet.</summary>
    public static readonly string[] OperationClasses = { Continuous, "BATCH_RECIPE" };

    /// <summary>The stored JSON of a request (null = nothing declared); throws StructureValidationException on a bad word.</summary>
    public static string? ToJson(LoopClassRequest? req)
    {
        var kind = Word(req?.MeasurementKind, MeasurementKinds, "Measurement kind");
        var op = Word(req?.OperationClass, OperationClasses, "Operation class");
        var o = new JsonObject();
        if (kind is not null && kind != Direct) o[MeasurementKindKey] = kind;
        if (op is not null && op != Continuous) o[OperationClassKey] = op;
        return o.Count == 0 ? null : o.ToJsonString();
    }

    /// <summary>The view of a stored value (null, unreadable or unknown words = the defaults).</summary>
    public static LoopClassView View(string loopId, string? json)
    {
        var (kind, op) = Declared(json);
        return new LoopClassView(loopId, kind ?? Direct, op ?? Continuous);
    }

    /// <summary>The declared non-default words of a stored value; null where nothing valid is declared.</summary>
    public static (string? MeasurementKind, string? OperationClass) Declared(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return (null, null);
            return (Known(r, MeasurementKindKey, MeasurementKinds, Direct), Known(r, OperationClassKey, OperationClasses, Continuous));
        }
        catch (JsonException) { return (null, null); }
    }

    private static string? Known(JsonElement r, string key, string[] words, string dflt)
    {
        if (!r.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var w = v.GetString()!.Trim().ToUpperInvariant();
        return words.Contains(w) && w != dflt ? w : null;
    }

    private static string? Word(string? raw, string[] words, string what)
    {
        var w = raw?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(w)) return null;
        if (!words.Contains(w)) throw new StructureValidationException($"{what} must be one of {string.Join(", ", words)}.");
        return w;
    }
}
