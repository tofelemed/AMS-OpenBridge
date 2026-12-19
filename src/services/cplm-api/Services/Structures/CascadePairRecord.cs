// Loop types Phase 3, System Response (CHG-293 storage, CHG-294 envelope): the CASCADE_PAIR_RESPONSE record the Response job
// writes beside its G12 results on traverse.cpa.clpm.response.results.v1 (key = the master loop id). It carries the
// model-based speed ratio of a cascade (outer / inner effective time) that replaces Phase 2's integral-time proxy. Pure: the
// parse, the "did the structure's ratio change" rule that decides a republish, and the envelope value. No database.
using System.Text.Json;

namespace Traverse.CplmApi.Services.Structures;

/// <summary>One parsed pair record; <see cref="Json"/> is the record as received (stored verbatim).</summary>
public sealed record CascadePairRecord(
    Guid PairRecordId, Guid StructureId, string? MasterLoopId, string? SlaveLoopId,
    double? SpeedRatio, string State, string? Reason, string Basis, double? RatioLowerBound,
    Guid? InnerEventId, Guid? OuterEventId, string? InnerModelState, string? OuterModelState,
    long ComputedAtMs, string Purpose, string Json)
{
    public const string RecordKind = "CASCADE_PAIR_RESPONSE";
    public const string DefaultState = "NOT_RESOLVABLE";
    public const string DefaultBasis = "MODEL";

    /// <summary>True when the record's top-level record_kind is CASCADE_PAIR_RESPONSE (a G12 result has no record_kind).</summary>
    public static bool IsPairRecord(JsonElement root) => S(root, "record_kind") == RecordKind;

    /// <summary>Cheap form for the consumer's topic routing: the marker string first, then a parse to be sure.</summary>
    public static bool IsPairRecord(string json)
    {
        if (!json.Contains(RecordKind, StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return IsPairRecord(doc.RootElement);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// The record, or null when it is malformed: not an object, or no parsable pair_record_id / structure_id. Every other
    /// field is optional (numbers may be null): a missing state is NOT_RESOLVABLE, a missing basis MODEL, a missing purpose
    /// LIVE, a missing computed_at_ms 0.
    /// </summary>
    public static CascadePairRecord? TryParse(JsonElement root, string json)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (G(S(root, "pair_record_id")) is not { } pairId || G(S(root, "structure_id")) is not { } structureId) return null;
        var inner = Obj(root, "inner");
        var outer = Obj(root, "outer");
        return new CascadePairRecord(pairId, structureId,
            S(root, "master_loop_id") ?? S(root, "loop_id"), S(root, "slave_loop_id"),
            D(root, "speed_ratio"), Text(S(root, "speed_ratio_state")) ?? DefaultState, Text(S(root, "speed_ratio_reason")),
            Text(S(root, "speed_ratio_basis")) ?? DefaultBasis, D(root, "ratio_lower_bound"),
            G(S(inner, "event_id")), G(S(outer, "event_id")), S(inner, "model_state"), S(outer, "model_state"),
            L(root, "computed_at_ms") ?? 0L, Text(S(root, "purpose")) ?? "LIVE", json);
    }

    /// <summary>The members whose envelopes carry the ratio: master and slave, distinct, blanks left out.</summary>
    public IReadOnlyList<string> Members() =>
        new[] { MasterLoopId, SlaveLoopId }.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!.Trim())
            .Distinct(StringComparer.Ordinal).ToList();

    private static JsonElement Obj(JsonElement e, string n) =>
        e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
    private static string? S(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static long? L(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : null;
    private static double? D(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
    private static Guid? G(string? s) => Guid.TryParse(s, out var g) ? g : null;
    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>What the republish decision compares: a structure's newest (state, value, reason).</summary>
public sealed record CascadePairSummary(string State, double? Value, string? Reason);

/// <summary>The speedRatio value a CASCADE membership of cplm.loop.structure carries (CHG-294): the structure's newest record.
/// R02 M1 (CHG-394): the inner and outer models' states (VALIDATED / CANDIDATE) ride along so the engine can tell a validated
/// identified ratio (it may confirm a cause) from a provisional one; null = not known (the engine reads it as provisional).</summary>
public sealed record EnvelopeSpeedRatio(double? Value, string State, string Basis, string? Reason, long AtMs, Guid? InnerEventId, Guid? OuterEventId,
    string? InnerModelState = null, string? OuterModelState = null)
{
    /// <summary>The JSON object, keys in the order the engine's parser documents: value, state, basis, reason, atMs,
    /// innerEventId, outerEventId, then innerModelState / outerModelState only when known (R02 M1).</summary>
    public Dictionary<string, object?> ToJsonObject()
    {
        var d = new Dictionary<string, object?>
        {
            ["value"] = Value,
            ["state"] = State,
            ["basis"] = Basis,
            ["reason"] = Reason,
            ["atMs"] = AtMs,
            ["innerEventId"] = InnerEventId?.ToString(),
            ["outerEventId"] = OuterEventId?.ToString(),
        };
        if (!string.IsNullOrWhiteSpace(InnerModelState)) d["innerModelState"] = InnerModelState.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(OuterModelState)) d["outerModelState"] = OuterModelState.Trim().ToUpperInvariant();
        return d;
    }
}

public static class CascadePairRules
{
    /// <summary>The value the "changed" rule compares: rounded to 0.1 (5.24 and 5.16 are both 5.2), null stays null.</summary>
    public static double? Rounded(double? v) => v is { } x ? Math.Round(x, 1, MidpointRounding.AwayFromZero) : null;

    /// <summary>
    /// CHG-294: republish the members' envelopes only when the structure's newest (state, value rounded to 0.1, reason)
    /// moved. Nothing before and nothing after = no change; the first record of a structure is a change.
    /// </summary>
    public static bool Changed(CascadePairSummary? before, CascadePairSummary? after)
    {
        if (before is null || after is null) return before is not null || after is not null;
        return !string.Equals(before.State, after.State, StringComparison.Ordinal)
               || Rounded(before.Value) != Rounded(after.Value)
               || !string.Equals(before.Reason, after.Reason, StringComparison.Ordinal);
    }
}
