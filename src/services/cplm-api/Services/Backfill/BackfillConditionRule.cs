using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>What happens to one condition the recalculation's detector replay found over a gap. Clean: this run's row is kept
/// and live rows that came back into its span (a redelivered live restart) are removed again.</summary>
public enum BackfillConditionAction { Insert, Replace, Clean, Skip }

/// <summary>A stored condition of the same loop, gate and kind that the new condition's id or span meets.</summary>
public sealed record StoredCondition(string LoopId, long StartMs, long LastMs, long? EndMs, string State, string CloseReason,
    Guid? AnalysisRunId)
{
    public long SpanEndMs => EndMs ?? LastMs;
}

/// <summary>The condition the job sent; its id is (loop, gate, kind, start_ms) and its span ends at end_ms (last_ms when open).</summary>
public sealed record IncomingCondition(string LoopId, string Gate, string Kind, string State, long StartMs, long EndMs,
    string CloseReason, Guid RunId);

/// <summary>The action and the stored conditions it removes (deleted in its transaction, recorded on the new condition).
/// <paramref name="BlockedBy"/>: on a Skip, the stored condition that kept the new one out (null for the other skips).</summary>
public sealed record BackfillConditionDecision(BackfillConditionAction Action, IReadOnlyList<StoredCondition> Replaced, string Reason,
    StoredCondition? BlockedBy = null);

/// <summary>
/// CHG-235 (data-gap backfill, Task 4.3 Part B) - the bounded recalculation replays the live ConditionDetector over the gap
/// and sends each condition, with purpose BACKFILL and its analysis_run_id, to its own topic
/// traverse.cpa.clpm.condition.backfill.v1 (ruling 28 Nov: never the live topic, which Fusion reads). The rule (pure, no
/// database) for one such record against the stored conditions of its loop, gate and kind that share its id or overlap its
/// span (touching ends do not overlap: a freeze closed at a sample and the next one starting at it):
///   no analysis_run_id                     -> Skip (checked by the caller before any database work);
///   not CLOSED (the run's OPEN / UPDATE)   -> Skip: a condition is stored once, from its CLOSED record, so a condition still
///                                             open at the end of the run never becomes an open row nobody closes;
///   the same id stored by this run         -> Skip (inserted once); Clean when live rows came back into its span;
///   the same id closed by SOURCE_GAP (live, or an earlier run) -> Replace in place;
///   the same id otherwise (complete, or open) -> Skip, the row is never touched;
///   overlapping, closed by SOURCE_GAP, not this run's -> replaced;
///   overlapping, the live restart after the gap: closed, starts after the new start, ends within the new span -> replaced
///                                             (live split the condition at the gap; the recalculated one covers both parts);
///   any other overlapping row (open, complete from an earlier start, this run's) -> Skip: the time is already recorded;
///   otherwise                              -> Insert.
/// A new condition itself closed by SOURCE_GAP (the historian still has a hole) replaces only gap-closed rows it reaches
/// beyond, and never a live restart.
/// Fix round 1 (ruling): the backfill topic has no order against the live topic, so the live write is guarded on its insert
/// as well (<see cref="SupersedingLookupSql"/>): a live condition whose span meets a recalculated one is never written, and a
/// deleted live restart cannot come back. Clean stays as a defence for rows written without that guard (an older image).
/// </summary>
public static class BackfillConditionRule
{
    public const string Closed = "CLOSED";
    /// <summary>The close reason the live detector gives every open condition at a source gap.</summary>
    public const string SourceGap = "SOURCE_GAP";
    /// <summary>Lookup bound for an overlapping condition that started before the new one (a pinned valve can sit at its limit
    /// for days); the same id is always found.</summary>
    public const long MaxLookbackMs = 30L * 24 * 3600 * 1000;

    /// <summary>
    /// The extra WHERE of the live upsert's ON CONFLICT: a live record closed by SOURCE_GAP never overwrites a condition a
    /// recalculation stored (evidence carries its analysis_run_id). The live job sends that record when the first sample after
    /// the gap arrives, so only a consumer restart or a replay can bring it after the recalculation. Every other live record
    /// is applied as before.
    /// </summary>
    public const string LiveUpsertGuard =
        "NOT ((analytics.condition_event.evidence->>'analysis_run_id') IS NOT NULL AND EXCLUDED.close_reason = 'SOURCE_GAP')";

    /// <summary>True for a record with purpose BACKFILL (case and spaces ignored); see <see cref="BackfillTopicGuard.IsBackfillRecord"/>.</summary>
    public static bool IsBackfillRecord(string json) => BackfillTopicGuard.IsBackfillRecord(json);

    /// <summary>The record's analysis_run_id; null when missing, blank, not a GUID or empty.</summary>
    public static Guid? RunIdOf(string json) => BackfillResponseRule.RunIdOf(TopLevelString(json, "analysis_run_id"));

    public static IncomingCondition Incoming(ConditionRow row, Guid runId) =>
        new(row.LoopId, row.Gate, row.Kind, row.State, row.StartMs, row.EndMs ?? row.LastMs, row.CloseReason, runId);

    public static bool ClosedByGap(string? state, string? reason) =>
        string.Equals(state, Closed, StringComparison.Ordinal) && string.Equals(reason, SourceGap, StringComparison.Ordinal);

    public static bool Overlaps(StoredCondition s, IncomingCondition e) => s.StartMs < e.EndMs && s.SpanEndMs > e.StartMs;

    /// <summary>Two spans of one loop, gate and kind meet: the same start (the same condition), or they overlap. Touching ends
    /// do not meet. The C# twin of <see cref="SupersedingLookupSql"/>'s span test.</summary>
    public static bool SpansMeet(long aStart, long aEnd, long bStart, long bEnd) => aStart == bStart || (aStart < bEnd && aEnd > bStart);

    /// <summary>
    /// Fix round 1 (controller ruling): the recalculated condition (evidence carries an analysis_run_id) of the live record's
    /// loop, gate and kind whose span meets the live span [start_ms, end_ms or last_ms]. The live upsert writes nothing when
    /// one exists. Served by the partial index ix_condition_event_recalculated, which holds only recalculated rows, so a live
    /// write that no recalculation covers costs one probe of a nearly empty index.
    /// </summary>
    public const string SupersedingLookupSql = """
        SELECT 1 FROM analytics.condition_event r
        WHERE lower(r.loop_id) = lower(@LoopId) AND r.gate = @Gate AND r.kind = @Kind
          AND (r.evidence->>'analysis_run_id') IS NOT NULL
          AND r.start_ms <= COALESCE(@EndMs, @LastMs)
          AND (r.start_ms = @StartMs OR (r.start_ms < COALESCE(@EndMs, @LastMs) AND COALESCE(r.end_ms, r.last_ms) > @StartMs))
        LIMIT 1
        """;

    public static BackfillConditionDecision Decide(IncomingCondition e, IReadOnlyList<StoredCondition> stored)
    {
        if (!string.Equals(e.State, Closed, StringComparison.Ordinal))
            return Skip("only the CLOSED record of a recalculated condition is stored");
        var newClosedByGap = ClosedByGap(e.State, e.CloseReason);
        var same = stored.FirstOrDefault(s => s.StartMs == e.StartMs);
        var others = stored.Where(s => s.StartMs != e.StartMs && Overlaps(s, e)).ToList();

        if (same is not null && same.AnalysisRunId == e.RunId)
        {
            var back = others.Where(s => Replaceable(s, e, newClosedByGap)).ToList();
            return back.Count == 0 ? Skip("already stored by this run")
                : new BackfillConditionDecision(BackfillConditionAction.Clean, back, "live rows inside this run's condition removed again");
        }
        if (same is not null && !Replaceable(same, e, newClosedByGap))
            return Skip(ClosedByGap(same.State, same.CloseReason) ? "still closed by a gap: no further than the stored condition"
                : $"stored {same.State} condition kept", same);
        if (others.FirstOrDefault(s => !Replaceable(s, e, newClosedByGap)) is { } blocking)
            return Skip($"overlaps the stored {blocking.State} condition starting {blocking.StartMs}", blocking);

        var replaced = (same is null ? others : others.Prepend(same)).ToList();
        return replaced.Count == 0
            ? new BackfillConditionDecision(BackfillConditionAction.Insert, replaced, "new condition")
            : new BackfillConditionDecision(BackfillConditionAction.Replace, replaced, "condition split or closed by a gap replaced");
    }

    /// <summary>A stored condition (same id or overlapping) the new one may remove: not this run's, and either closed by the
    /// gap (reached beyond when the new one is gap-closed too) or the live restart after the gap.</summary>
    private static bool Replaceable(StoredCondition s, IncomingCondition e, bool newClosedByGap)
    {
        if (s.AnalysisRunId == e.RunId || !string.Equals(s.State, Closed, StringComparison.Ordinal)) return false;
        if (string.Equals(s.CloseReason, SourceGap, StringComparison.Ordinal)) return !newClosedByGap || e.EndMs > s.SpanEndMs;
        return !newClosedByGap && s.StartMs > e.StartMs && s.SpanEndMs <= e.EndMs;
    }

    /// <summary>
    /// The stored evidence: the detector's evidence as received plus <c>analysis_run_id</c>, <c>recalculated_at</c> (ISO-8601
    /// UTC, milliseconds, as the gate results and response events carry it) and, when it replaced conditions,
    /// <c>replaced_conditions</c> - the record of each one (start, last, end, state, close reason, run). The table has no
    /// other JSON column and no run column, so the provenance lives here (no schema change). Evidence that is not a JSON
    /// object is replaced by one.
    /// </summary>
    public static string StampEvidence(string evidence, Guid runId, DateTimeOffset at, IReadOnlyList<StoredCondition> replaced)
    {
        JsonObject obj;
        try { obj = JsonNode.Parse(string.IsNullOrWhiteSpace(evidence) ? "{}" : evidence) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { obj = new JsonObject(); }
        obj["analysis_run_id"] = runId.ToString();
        obj["recalculated_at"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        if (replaced.Count > 0)
        {
            var list = new JsonArray();
            foreach (var s in replaced)
            {
                list.Add(new JsonObject
                {
                    ["start_ms"] = s.StartMs, ["last_ms"] = s.LastMs, ["end_ms"] = s.EndMs, ["state"] = s.State,
                    ["close_reason"] = s.CloseReason, ["analysis_run_id"] = s.AnalysisRunId?.ToString(),
                });
            }
            obj["replaced_conditions"] = list;
        }
        return obj.ToJsonString();
    }

    private static BackfillConditionDecision Skip(string reason, StoredCondition? blockedBy = null) =>
        new(BackfillConditionAction.Skip, Array.Empty<StoredCondition>(), reason, blockedBy);

    private static string? TopLevelString(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var p)
                   && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
