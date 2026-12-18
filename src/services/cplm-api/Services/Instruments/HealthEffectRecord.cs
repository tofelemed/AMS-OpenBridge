using System.Text.Json;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>
/// One HEALTH_EFFECT record (CHG-304), written by the Fusion job on traverse.cpa.context.instrument-health.v1: for one loop
/// window, what instrument health changes in the diagnosis (with health vs without), and whether it was applied (ENFORCE) or
/// only watched (WATCH).
/// </summary>
public sealed record HealthEffect(
    string LoopId, string WindowKind, DateTime WindowStart, DateTime WindowEnd, string? HealthMode, bool Applied, string[] Changed,
    string[] Effects, string? WithDiagnosis, string? WithoutDiagnosis, DateTime EmittedAt);

public static class HealthEffectRecord
{
    public const string Kind = "HEALTH_EFFECT";
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    public static readonly TimeSpan PruneEvery = TimeSpan.FromHours(1);

    /// <summary>
    /// Pure parse. Throws (the caller turns it into a rejected record) when the loop, the window kind or the window end is missing
    /// or of the wrong type; optional fields default (start = end, applied false, empty lists, emitted = <paramref name="now"/>).
    /// </summary>
    public static HealthEffect Parse(JsonElement root, DateTime now)
    {
        var loop = Text(root, "loop_id");
        var kind = Text(root, "window_kind");
        if (string.IsNullOrWhiteSpace(loop) || loop.Length > 64) throw new FormatException("HEALTH_EFFECT needs loop_id (max 64)");
        if (string.IsNullOrWhiteSpace(kind) || kind.Length > 8) throw new FormatException("HEALTH_EFFECT needs window_kind (max 8)");
        var end = Ms(root, "window_end_ms") ?? throw new FormatException("HEALTH_EFFECT needs window_end_ms");
        var start = Ms(root, "window_start_ms") ?? end;
        return new HealthEffect(loop, kind, start, end, Text(root, "health_mode"),
            root.TryGetProperty("applied", out var a) && a.ValueKind == JsonValueKind.True,
            Strings(root, "changed"), Strings(root, "effects"), Diagnosis(root, "with"), Diagnosis(root, "without"),
            Ms(root, "emitted_at_ms") ?? now);
    }

    /// <summary>Whether the 90-day delete is due (once per hour per process).</summary>
    public static bool PruneDue(DateTime? lastPrune, DateTime now) => lastPrune is null || now - lastPrune.Value >= PruneEvery;

    private static string? Text(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A millisecond time: absent / null = null; a number that is not a positive integer throws.</summary>
    private static DateTime? Ms(JsonElement e, string n)
    {
        if (!e.TryGetProperty(n, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        var ms = v.GetInt64();
        if (ms <= 0) throw new FormatException($"{n} must be a positive time");
        return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
    }

    private static string[] Strings(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : Array.Empty<string>();

    private static string? Diagnosis(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Object ? Text(v, "diagnosis") : null;
}
