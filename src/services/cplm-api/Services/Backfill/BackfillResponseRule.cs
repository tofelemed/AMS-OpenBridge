using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>What happens to one System Response event captured over a gap.</summary>
public enum BackfillResponseAction { Insert, Replace, Skip }

/// <summary>A stored response event of the same loop that the new event's id or span meets.</summary>
/// <param name="Reviewed">A system model created from this event carries a review decision (revision above 1, a reviewer,
/// or ACTIVE_BASELINE).</param>
public sealed record StoredResponseEvent(Guid EventId, Guid MethodRunId, long T0Ms, long? TEndMs, string CaptureState,
    string CensorReason, Guid? AnalysisRunId, bool Reviewed);

/// <summary>The event the bounded recalculation sent: its span is window_start_ms (the step) to window_end_ms.</summary>
public sealed record IncomingResponseEvent(Guid EventId, Guid MethodRunId, long T0Ms, long TEndMs, Guid RunId,
    string CaptureState, string CensorReason);

/// <summary>The action and the stored events the new event replaces (deleted in its transaction, recorded on it).</summary>
public sealed record BackfillResponseDecision(BackfillResponseAction Action, IReadOnlyList<StoredResponseEvent> Replaced, string Reason);

/// <summary>
/// CHG-235 (data-gap backfill, Task 4.2 Part B) - the bounded recalculation job replays the live response capture over the
/// gap and sends each closed event to its own backfill topic (traverse.cpa.clpm.response.results.backfill.v1, ruling 28 Nov;
/// read only by cplm-api) with purpose BACKFILL and its analysis_run_id. The rule (pure, no
/// database) for one such event against the stored events of its loop that share its id or overlap its span:
///   no analysis_run_id                                  -> Skip (checked by the caller before any database work);
///   the same id is stored by this run                   -> Skip (a redelivered message: inserted once);
///   the same id is stored and is censored by the gap (capture CENSORED, censor SOURCE_GAP), not reviewed, not this run's
///                                                       -> Replace in place (the step under the same bundle names the same event);
///   the same id is stored otherwise (accepted, another censor reason, reviewed) -> Skip, the row is never touched;
///   another id at the same step (t0) that is not replaceable -> Skip (a bundle change gave the live capture another id:
///                                                          the step is recorded once);
///   gap-censored, unreviewed events overlapping the span -> Replace (each one deleted and recorded);
///   otherwise                                           -> Insert.
/// A new event that is itself censored by the gap (the historian still has a hole) never replaces a gap-censored one.
/// Accepted (not censored) and reviewed events are never replaced; model review states follow the store's rules.
/// </summary>
public static class BackfillResponseRule
{
    public const string Censored = "CENSORED";
    /// <summary>The censor reason the live capture (CaptureStateMachine.onSourceGap) gives the open event at a source gap.</summary>
    public const string SourceGap = "SOURCE_GAP";
    /// <summary>Lookup bound for overlapping events: a capture lasts at most g12-max-capture-s (default 4 h).</summary>
    public const long MaxEventSpanMs = 24L * 3600 * 1000;

    /// <summary>
    /// The WHERE of the live upsert's ON CONFLICT: a live record (no run id) censored by the gap never overwrites an event a
    /// recalculation stored (purpose LIVE with a run id). The live job emits that record only when the first sample after
    /// the gap arrives, so it can come after the recalculation, or again in a replay. Every other re-delivery updates as before.
    /// </summary>
    public const string LiveUpsertGuard = """
        NOT (analytics.response_event.analysis_run_id IS NOT NULL AND analytics.response_event.purpose = 'LIVE'
             AND EXCLUDED.analysis_run_id IS NULL AND EXCLUDED.capture_state = 'CENSORED' AND EXCLUDED.censor_reason = 'SOURCE_GAP')
        """;

    /// <summary>The run id of a BACKFILL event; null when missing, blank, not a GUID or empty (the job writes "" when it has none).</summary>
    public static Guid? RunIdOf(string? raw) =>
        Guid.TryParse(raw?.Trim(), out var g) && g != Guid.Empty ? g : null;

    public static bool CensoredByGap(string? captureState, string? censorReason) =>
        string.Equals(captureState, Censored, StringComparison.Ordinal) && string.Equals(censorReason, SourceGap, StringComparison.Ordinal);

    /// <summary>A stored event this run may replace: censored by the gap, not reviewed, not already this run's own row.</summary>
    public static bool Replaceable(StoredResponseEvent s, Guid runId) =>
        CensoredByGap(s.CaptureState, s.CensorReason) && !s.Reviewed && s.AnalysisRunId != runId;

    public static bool Overlaps(StoredResponseEvent s, IncomingResponseEvent e) =>
        s.T0Ms <= e.TEndMs && (s.TEndMs ?? s.T0Ms) >= e.T0Ms;

    public static BackfillResponseDecision Decide(IncomingResponseEvent e, IReadOnlyList<StoredResponseEvent> stored)
    {
        var newIsGapCensored = CensoredByGap(e.CaptureState, e.CensorReason);
        var same = stored.FirstOrDefault(s => s.EventId == e.EventId);
        if (same is not null)
        {
            if (same.AnalysisRunId == e.RunId) return Skip("already stored by this run");
            if (!Replaceable(same, e.RunId)) return Skip(same.Reviewed ? "reviewed event kept" : $"stored {same.CaptureState} event kept");
            if (newIsGapCensored) return Skip("still censored by a gap: no better than the stored event");
        }
        else if (stored.FirstOrDefault(s => s.T0Ms == e.T0Ms && !Replaceable(s, e.RunId)) is { } step)
        {
            return Skip($"the step is already recorded as event {step.EventId}");
        }

        var replaced = stored.Where(s => s.EventId == e.EventId || (Replaceable(s, e.RunId) && Overlaps(s, e))).ToList();
        if (replaced.Count == 0) return new BackfillResponseDecision(BackfillResponseAction.Insert, replaced, "new event");
        if (newIsGapCensored) return Skip("still censored by a gap: no better than the stored event");
        return new BackfillResponseDecision(BackfillResponseAction.Replace, replaced, "gap-censored event replaced");
    }

    /// <summary>Final-review minor 7: the event row was not written, so its transaction is rolled back - nothing is inserted
    /// and nothing is replaced (the stored events stay).</summary>
    public static BackfillResponseDecision NotWritten(BackfillResponseDecision decision) =>
        new(BackfillResponseAction.Skip, Array.Empty<StoredResponseEvent>(), "the event row was not written: " + decision.Reason);

    /// <summary>The event the job sent, read from its G12Result record (subgate B carries the capture state).</summary>
    public static IncomingResponseEvent Incoming(JsonElement root, Guid eventId, Guid methodRunId, Guid runId)
    {
        var b = Obj(Obj(Obj(root, "subgates"), "B"), "outputs");
        var t0 = Long(root, "window_start_ms") ?? 0L;
        return new IncomingResponseEvent(eventId, methodRunId, t0, Long(root, "window_end_ms") ?? t0, runId,
            Str(b, "capture_state") ?? "UNKNOWN", Str(b, "censor_reason") ?? "");
    }

    /// <summary>
    /// Coordinator ruling 2: the time a model built from this event is dated by (system_model.created_at, the only time column
    /// the model readers order by). That is the event end, else its start; null (= now) when the record carries neither. A live
    /// model is written within seconds of its event end, so both sort by data time, and a recalculated model never becomes "the
    /// newest" just because it was written late. The storage time stays on the event (response_event.created_at and
    /// result.recalculated_at).
    /// </summary>
    public static long? ModelDataTimeMs(IncomingResponseEvent e) =>
        e.TEndMs > 0 ? e.TEndMs : e.T0Ms > 0 ? e.T0Ms : null;

    /// <summary>
    /// The stored result:the record as received plus <c>recalculated_at</c> (ISO-8601 UTC, milliseconds, as the gate results
    /// carry it) and, when it replaced events, <c>replaced_events</c> - the record of each one (id, method run, span, capture
    /// state, censor reason, run). A payload that is not a JSON object is returned unchanged.
    /// </summary>
    public static string StampPayload(string json, DateTimeOffset at, IReadOnlyList<StoredResponseEvent> replaced)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException) { return json; }
        if (node is not JsonObject obj) return json;
        obj["recalculated_at"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        if (replaced.Count > 0)
        {
            var list = new JsonArray();
            foreach (var s in replaced)
            {
                list.Add(new JsonObject
                {
                    ["event_id"] = s.EventId.ToString(), ["method_run_id"] = s.MethodRunId.ToString(),
                    ["t0_ms"] = s.T0Ms, ["t_end_ms"] = s.TEndMs, ["capture_state"] = s.CaptureState,
                    ["censor_reason"] = s.CensorReason, ["analysis_run_id"] = s.AnalysisRunId?.ToString(),
                });
            }
            obj["replaced_events"] = list;
        }
        return obj.ToJsonString();
    }

    private static BackfillResponseDecision Skip(string reason) =>
        new(BackfillResponseAction.Skip, Array.Empty<StoredResponseEvent>(), reason);

    private static JsonElement Obj(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Object ? p : default;

    private static string? Str(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static long? Long(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : null;
}
