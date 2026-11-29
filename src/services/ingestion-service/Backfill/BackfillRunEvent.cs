using System.Text.Json;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228: one state change of a backfill run on traverse.cpa.backfill.runs.v1 (key = backfill id).
/// Origin is "ingestion" or "cplm-api"; each service ignores its own events. ResultsUpdated / DaysUpdated are
/// sent by cplm-api on DONE only and are null otherwise. LoopIds of ingestion's LOADED event (Task 1.2g): all the run's
/// loops for a MANUAL run; for an AUTO or LATE_LIVE run only the loops that published a sample in it (or, for an empty
/// run that overlaps a FAILED run which published, the loops shared with that run). cplm-api recalculates exactly these.
/// </summary>
public sealed record BackfillRunEvent(
    Guid BackfillId, string State, IReadOnlyList<string> LoopIds, long FromMs, long ToMs, string Mode,
    long Published, string Origin, DateTimeOffset At)
{
    public long? ResultsUpdated { get; init; }
    public long? DaysUpdated { get; init; }
    /// <summary>Read only: cplm-api's "error" key (nullable): the FAILED reason, or the DONE note "results too old to
    /// recalculate". ToJson does not write it.</summary>
    public string? Error { get; init; }

    /// <summary>CHG-228 Task 1.5b: the reader of the same snake_case JSON. Null when the text is not a run event
    /// (not JSON, no valid backfill_id, no state or no origin).</summary>
    public static BackfillRunEvent? TryParse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (!Guid.TryParse(Str(r, "backfill_id"), out var id)) return null;
            var state = Str(r, "state");
            var origin = Str(r, "origin");
            if (string.IsNullOrEmpty(state) || string.IsNullOrEmpty(origin)) return null;
            var loops = r.TryGetProperty("loop_ids", out var l) && l.ValueKind == JsonValueKind.Array
                ? l.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : new List<string>();
            var at = DateTimeOffset.TryParse(Str(r, "at"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.UtcNow;
            return new BackfillRunEvent(id, state, loops, Num(r, "from_ms") ?? 0, Num(r, "to_ms") ?? 0,
                Str(r, "mode") ?? "", Num(r, "published") ?? 0, origin, at)
            {
                ResultsUpdated = Num(r, "results_updated"),
                DaysUpdated = Num(r, "days_updated"),
                Error = Str(r, "error"),
            };
        }
        catch (JsonException) { return null; }
    }

    private static string? Str(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Num(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    public string ToJson() => JsonSerializer.Serialize(new
    {
        backfill_id = BackfillId,
        state = State,
        loop_ids = LoopIds,
        from_ms = FromMs,
        to_ms = ToMs,
        mode = Mode,
        published = Published,
        origin = Origin,
        at = BackfillTime.Iso(At.UtcDateTime),   // final review M2: InvariantCulture (fa-IR would write a Persian year)
        results_updated = ResultsUpdated,
        days_updated = DaysUpdated,
    });
}
