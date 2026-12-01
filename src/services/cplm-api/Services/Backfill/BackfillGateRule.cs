using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>What happens to one recalculated gate result. <see cref="Failed"/> is the writer's outcome for a row the
/// database refused (never a decision of the rule). Final-review fixes (CHG-233): <see cref="Unchanged"/> = the stored row
/// already says the same (fingerprint equal: no update, no revision); <see cref="KeptAssumedQuality"/> = a row judged on
/// assumed historian quality met a stored row (CHG-242: and held no more samples, or the switch is off);
/// <see cref="DroppedNoRun"/> = a BACKFILL row without analysis_run_id (the writer's guard: never stored as an unmarked live
/// row). The values index the tallies: append only.</summary>
public enum BackfillGateAction { Insert, Replace, Skip, Failed, Unchanged, KeptAssumedQuality, DroppedNoRun }

/// <summary>The LIVE / flink row stored for the window of a recalculated result (the newest one when several bundles exist).
/// <see cref="Gates"/> = its gate statuses as <see cref="BackfillGateRule.CanonicalGates(string?)"/> writes them.</summary>
public sealed record StoredLiveGate(long Id, DateTime WindowEnd, string? Diagnosis, int SampleCount, string BundleHash, Guid? AnalysisRunId)
{
    public string Gates { get; init; } = "";

    /// <summary>The row's fingerprint (<see cref="BackfillGateRule.Fingerprint"/>).</summary>
    public string Fingerprint => BackfillGateRule.Fingerprint(Diagnosis, Gates, SampleCount, BundleHash);
}

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.3) - the bounded recalculation job writes its rows to the gate-results topic with
/// purpose BACKFILL and calculation_source flink; cplm-api maps each onto the LIVE / flink row of the same (loop, window
/// kind, window end), whatever that row's bundle hash. The rule (pure, no database):
///   no LIVE row                                      -> Insert (as LIVE / flink, the job's hash and run id);
///   the row already carries this run's id            -> Skip (a redelivered message: no second revision);
///   the row is INSUFFICIENT_DATA or the run is RECALCULATE_ALL, and the new sample count is at least the stored one
///                                                    -> Replace in place (the old version goes to the revision table first;
///                                                       the row takes the job's bundle hash, so the row, its payload and
///                                                       its method_run_ids agree - controller ruling, fix round 1),
///                                                       unless another row already holds the job's hash at that window
///                                                       (the unique key): then Skip;
///   anything else                                    -> Skip.
/// Final-review fixes (CHG-233):
///   B-I2: a replacement whose fingerprint (diagnosis + gate statuses + sample_count + bundle_hash) equals the stored row's
///         -> Unchanged: nothing is written (no update, no revision, no stamp, no KPI history point, no evidence re-pack), so
///            a second run over the same range changes nothing;
///   C-I3 / ruling (b): a row with top-level "historian_quality_assumed": true (its window held historian samples stored
///         without a quality) -> KeptAssumedQuality whenever a row is stored: it may only fill a missing window.
/// CHG-242 (v2.10.2, owner decision Q2, 1 Dec): with Cplm:Backfill:AssumedQualityMayReplace on (the setting's default) such a
///   row may replace a stored row only when it holds strictly MORE samples than the stored one (the gap it fills); it then
///   meets the rules above like any row (so fill-gaps still keeps a complete row). The same or fewer samples -> KeptAssumedQuality
///   (C-I3's own case: a live row judged on real quality is never replaced by the same data read as GOOD). Off = ruling (b).
///   The rule alone (switch not passed) is ruling (b); only the setting turns the replacement on.
/// The run mode is analysis_run.manifest->>'mode' (Task 3.4 writes it); missing or unknown is FILL_GAPS.
/// </summary>
public static class BackfillGateRule
{
    public const string Purpose = "BACKFILL";
    public const string FillGaps = "FILL_GAPS";
    public const string RecalculateAll = "RECALCULATE_ALL";
    /// <summary>The diagnosis of an incomplete window ("Not enough data").</summary>
    public const string Incomplete = "INSUFFICIENT_DATA";
    /// <summary>Owner decision 2 (28 Nov): a replaced result is kept on record this many days.</summary>
    public const int RevisionRetentionDays = 90;

    public static bool IsBackfill(string? purpose) =>
        !string.IsNullOrWhiteSpace(purpose) && purpose.Trim().Equals(Purpose, StringComparison.OrdinalIgnoreCase);

    /// <summary>CHG-233 (Task 3.5): the row is now the official result of its window (inserted or replaced) - only then does
    /// its KPI history point go to IoTDB. A skipped or failed row changed nothing and writes nothing.</summary>
    public static bool Stored(BackfillGateAction action) => action is BackfillGateAction.Insert or BackfillGateAction.Replace;

    public static string NormalizeMode(string? mode) =>
        !string.IsNullOrWhiteSpace(mode) && mode.Trim().Equals(RecalculateAll, StringComparison.OrdinalIgnoreCase)
            ? RecalculateAll : FillGaps;

    /// <param name="stored">The LIVE / flink row of the window, or null.</param>
    /// <param name="newSampleCount">The recalculated result's sample_count.</param>
    /// <param name="mode">The run mode (normalised here).</param>
    /// <param name="runId">The recalculated result's analysis_run_id.</param>
    /// <param name="jobHashHeldByAnotherRow">Another row already has (loop, kind, window end, flink, the job's hash).</param>
    /// <param name="incomingFingerprint">The recalculated row's <see cref="Fingerprint"/> (null = not compared).</param>
    /// <param name="qualityAssumed">The row carries top-level <c>historian_quality_assumed: true</c>.</param>
    /// <param name="assumedMayReplace">CHG-242: Cplm:Backfill:AssumedQualityMayReplace - such a row may replace a stored one
    /// when it holds more samples (false = ruling (b): it never replaces).</param>
    public static BackfillGateAction Decide(StoredLiveGate? stored, int newSampleCount, string mode,
        Guid? runId = null, bool jobHashHeldByAnotherRow = false, string? incomingFingerprint = null, bool qualityAssumed = false,
        bool assumedMayReplace = false)
    {
        if (stored is null) return BackfillGateAction.Insert;
        if (runId is not null && stored.AnalysisRunId == runId) return BackfillGateAction.Skip;
        if (qualityAssumed && !(assumedMayReplace && newSampleCount > stored.SampleCount)) return BackfillGateAction.KeptAssumedQuality;
        var replaceable = string.Equals(stored.Diagnosis, Incomplete, StringComparison.Ordinal)
                          || NormalizeMode(mode) == RecalculateAll;
        if (!replaceable || newSampleCount < stored.SampleCount || jobHashHeldByAnotherRow) return BackfillGateAction.Skip;
        return incomingFingerprint is not null && incomingFingerprint == stored.Fingerprint
            ? BackfillGateAction.Unchanged : BackfillGateAction.Replace;
    }

    /// <summary>B-I2: what decides whether a recalculated row says anything new - diagnosis, gate statuses, sample count and
    /// bundle hash. Method run ids, run id and stamps always differ, so they are left out.</summary>
    public static string Fingerprint(string? diagnosis, string? gates, int sampleCount, string bundleHash) =>
        string.Join('|', diagnosis ?? "", gates ?? "", sampleCount.ToString(CultureInfo.InvariantCulture), bundleHash);

    /// <summary>The statuses of a payload's <c>gates</c> object as "G0=PASS;G1=FAIL" (keys sorted ordinally; a value that is
    /// not a string is kept as its JSON text); "" when the object is missing or unreadable.</summary>
    public static string CanonicalGates(string? gatesJson)
    {
        if (string.IsNullOrWhiteSpace(gatesJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(gatesJson);
            return CanonicalGates(doc.RootElement);
        }
        catch (JsonException) { return ""; }
    }

    /// <summary>As above, for the <c>gates</c> element itself.</summary>
    public static string CanonicalGates(JsonElement gates) =>
        gates.ValueKind != JsonValueKind.Object ? ""
            : string.Join(';', gates.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => p.Name + "=" + (p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText())));

    /// <summary>The fingerprint of a recalculated message (its bundle hash bound as the live binder binds it).</summary>
    public static string FingerprintOf(JsonElement root)
    {
        string? Str(string n) => root.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        var samples = root.TryGetProperty("sample_count", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var n) ? n : 0;
        var gates = root.TryGetProperty("gates", out var g) ? CanonicalGates(g) : "";
        return Fingerprint(Str("diagnosis"), gates, samples, Str("bundle_hash") ?? "legacy");
    }

    /// <summary>
    /// CHG-242: the DONE note for a backfill whose recalculated results were kept because they rest on historian samples
    /// stored before quality was recorded (and, with <paramref name="assumedMayReplace"/> on, hold no more samples than the
    /// stored result); null when none was kept. Plain words for the backfill panel (backfill_run.error); review M-6: no
    /// "window" or "quality mark". With the switch off the reason is left out (there is no plain way to say it).
    /// </summary>
    public static string? KeptNote(long kept, bool assumedMayReplace)
    {
        if (kept <= 0) return null;
        var one = kept == 1;
        var head = one ? "1 result unchanged" : kept.ToString(CultureInfo.InvariantCulture) + " results unchanged";
        return assumedMayReplace ? head + ": no new samples in " + (one ? "its" : "their") + " time range" : head;
    }

    /// <summary>C-I3 / ruling (b): the row's window held historian samples stored without a quality.</summary>
    public static bool QualityAssumed(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("historian_quality_assumed", out var q)
        && q.ValueKind == JsonValueKind.True;

    /// <summary>
    /// The stored payload: the message as received plus <c>recalculated_at</c> (ISO-8601 UTC, milliseconds), which the
    /// loop result views show as "Recalculated after backfill". A payload that is not a JSON object is returned unchanged.
    /// </summary>
    public static string StampPayload(string json, DateTimeOffset at)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (System.Text.Json.JsonException) { return json; }
        if (node is not JsonObject obj) return json;
        obj["recalculated_at"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        return obj.ToJsonString();
    }
}
