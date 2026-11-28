using System.Text.Json;

namespace Traverse.CplmApi.Services;

/// <summary>The archived set of a boundary, as the recalculated set finds it.</summary>
public enum ArchivedSetState { Missing, Incomplete, Complete, Kept }

/// <summary>What the archiver does with a recalculated (BACKFILL) boundary set.</summary>
public enum BackfillArchiveAction { Add, Replace, Skip }

/// <summary>What one recalculated set came to in a pass (Waiting and Retry: decided again on the next pass).</summary>
public enum BackfillSetOutcome { Added, Replaced, Skipped, Waiting, Retry }

/// <summary>One pass over the recalculated sets: what they came to, and how many were probed (decided or found waiting).</summary>
public sealed record BackfillPassCounts(int Added, int Replaced, int Skipped, int Waiting, int Probed);

/// <summary>Whether the recalculated set may be judged now: its run's gate result is the official row (Proceed), not yet
/// (Wait: checked again next pass), or never will be in time / cannot be checked (Drop: left out).</summary>
public enum ResultGate { Proceed, Wait, Drop }

/// <summary>What one pass did with recalculated sets: added (no set before), replaced (an incomplete one), left out, and how
/// many still wait for their gate result to be stored.</summary>
public sealed record BackfillArchiveResult(int Added, int Replaced, int Skipped, int Waiting = 0);

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.5) - the archive rule for boundary evidence a recalculation emitted (provenance
/// purpose BACKFILL; same boundary_set_id as the live set, v5 of loop / kind / window end). Such a set takes part in this
/// rule ONLY, never in the live archive path, and only once its run's gate result is the official row of the window
/// (<see cref="BackfillResultWaits"/>; controller ruling I1 - otherwise the archive could hold evidence for a result that was
/// never stored, and lose the evidence of the one that was):
///   no archived set for the boundary AND the recalculated set complete -> Add (spec scenario 2: the missing 06:00 set is
///                                                                        written by the recalculation);
///   no archived set AND the recalculated set incomplete                -> Skip: an incomplete recalculated set is NEVER
///                                                                        added where no set exists (controller ruling);
///   archived set incomplete AND the recalculated complete              -> Replace (run row and pack in one transaction);
///   archived set complete AND the recalculated complete AND the run is RECALCULATE_ALL -> Replace (follow-up ruling:
///                                                                        evidence follows the official result);
///   otherwise (archived complete in FILL_GAPS, kept or pinned, or both incomplete) -> Skip.
/// Final-review B-I2: a RECALCULATE_ALL replace of a complete archived set whose artifacts are byte for byte the archived
/// ones (the same sha256 values, <see cref="SameArtifacts"/>) is skipped - an identical set is never packed again (also after
/// a restart, when the lookback's sets are decided once more).
/// Incomplete archived set: the archive's own definition, missing_count &gt; 0 (manifests not COMPLETE or failing their
/// checksum when packed); a set with no artifact at all; OR the set's "Not enough data" marker - its G15 decision record (the
/// fusion verdict's case, provenance case_state) says INSUFFICIENT_DATA, the incomplete gate-result diagnosis. An archived
/// set with artifacts but without a decision record is taken as complete (nothing says otherwise: never replaced).
/// Complete recalculated set: every artifact complete and verified AND its decision record present with another case.
/// </summary>
public static class EvidenceArchiveBackfillRule
{
    public const string Purpose = "BACKFILL";
    /// <summary>The incomplete gate-result diagnosis (G0 FAIL / not enough data), as the fusion decision record states it.</summary>
    public const string NotEnoughData = "INSUFFICIENT_DATA";
    /// <summary>SQL over analytics.evidence_manifest m: an artifact the recalculation emitted. Trimmed and case-blind, the
    /// comparison BackfillGateRule.IsBackfill makes for the gate results.</summary>
    public const string IsBackfill = "upper(btrim(m.provenance->>'purpose')) = 'BACKFILL'";
    /// <summary>SQL over analytics.evidence_manifest m: any other artifact (live sets never include a recalculated one).</summary>
    public const string NotBackfill = "COALESCE(upper(btrim(m.provenance->>'purpose')), '') <> 'BACKFILL'";

    public static ArchivedSetState StateOf(bool exists, bool kept, int artifactCount, int missingCount, string? caseState) =>
        !exists ? ArchivedSetState.Missing
        : kept ? ArchivedSetState.Kept
        : missingCount > 0 || artifactCount == 0 || caseState == NotEnoughData ? ArchivedSetState.Incomplete
        : ArchivedSetState.Complete;

    public static bool IsComplete(int missing, int artifacts, string? caseState) =>
        missing == 0 && artifacts > 0 && caseState is not null && caseState != NotEnoughData;

    /// <param name="recalculateAll">The run's mode is RECALCULATE_ALL (analysis_run.manifest->>'mode'): evidence follows the
    /// official result, so a complete set replaces even a complete archived one (the caller has checked the official row
    /// carries the run). FILL_GAPS: a complete archived set is never replaced.</param>
    /// <param name="identical">Final-review B-I2: the recalculated set's artifacts equal the archived set's (<see cref="SameArtifacts"/>);
    /// a complete archived set is then left as it is, whatever the mode.</param>
    public static BackfillArchiveAction Decide(ArchivedSetState archived, bool incomingComplete, bool recalculateAll = false,
        bool identical = false) => archived switch
    {
        ArchivedSetState.Missing when incomingComplete => BackfillArchiveAction.Add,
        ArchivedSetState.Incomplete when incomingComplete => BackfillArchiveAction.Replace,
        ArchivedSetState.Complete when incomingComplete && recalculateAll && !identical => BackfillArchiveAction.Replace,
        _ => BackfillArchiveAction.Skip,
    };

    /// <summary>B-I2: the two sets hold the same artifacts byte for byte - the same sha256 values, each as often (order and
    /// letter case ignored). Empty sets are never "the same".</summary>
    public static bool SameArtifacts(IReadOnlyCollection<string>? archivedShas, IReadOnlyCollection<string> incomingShas)
    {
        if (archivedShas is null || archivedShas.Count == 0 || archivedShas.Count != incomingShas.Count) return false;
        var a = archivedShas.Select(x => x.ToLowerInvariant()).OrderBy(x => x, StringComparer.Ordinal);
        var b = incomingShas.Select(x => x.ToLowerInvariant()).OrderBy(x => x, StringComparer.Ordinal);
        return a.SequenceEqual(b, StringComparer.Ordinal);
    }

    /// <summary>
    /// One archiver pass over the eligible recalculated sets, oldest first. <paramref name="probe"/> decides one set (null =
    /// it failed: logged by the caller, tried again next pass). CHG-233 re-review NB1 (controller ruling): only a set actually
    /// packed (added or replaced) uses the pack budget (what the live pass left of MaxSetsPerPass); a set found waiting for its
    /// gate row, skipped, retried or failed does not, so a run of waiting sets (unchanged rows of a RECALCULATE_ALL re-run)
    /// can no longer starve a set whose row did change. The probes have their own cap (BackfillMaxProbesPerPass), so a pass
    /// stays bounded. The pass stops before a probe once either limit is reached (a probe may pack).
    /// </summary>
    public static async Task<BackfillPassCounts> WorkPassAsync<T>(IEnumerable<T> eligible, int packBudget, int probeCap,
        Func<T, Task<BackfillSetOutcome?>> probe)
    {
        int added = 0, replaced = 0, skipped = 0, waiting = 0, probed = 0;
        foreach (var set in eligible)
        {
            if (added + replaced >= packBudget || probed >= Math.Max(1, probeCap)) break;
            probed++;
            switch (await probe(set))
            {
                case BackfillSetOutcome.Added: added++; break;
                case BackfillSetOutcome.Replaced: replaced++; break;
                case BackfillSetOutcome.Skipped: skipped++; break;
                case BackfillSetOutcome.Waiting: waiting++; break;
            }
        }
        return new BackfillPassCounts(added, replaced, skipped, waiting, probed);
    }

    /// <summary>The window's case from the set's G15 decision record (provenance case_state); null when there is none.</summary>
    public static string? CaseStateOf(IEnumerable<ArchivedManifest> manifests)
    {
        foreach (var m in manifests)
        {
            if (m.GateId != "G15" || m.ArtifactKind != "decision_record") continue;
            try
            {
                using var doc = JsonDocument.Parse(m.Provenance);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("case_state", out var c)
                    && c.ValueKind == JsonValueKind.String)
                    return c.GetString();
            }
            catch (JsonException) { }
        }
        return null;
    }
}

/// <summary>
/// CHG-233 (Task 3.5, ruling I1) - how long a recalculated set waits for its gate result. The set's evidence and its gate
/// result travel on different topics, so the result consumer may not have stored the row when the set settles: a set whose
/// run is not on the official row yet is checked again on each of the next <c>passes</c> archiver passes, then dropped (the
/// result was kept out, e.g. a complete live row a FILL_GAPS run does not replace). A set without an analysis run id cannot
/// be checked and is dropped at once. Per archiver instance (a restart gives each set its passes again: idempotent).
/// </summary>
public sealed class BackfillResultWaits
{
    private readonly Dictionary<(Guid Set, Guid? Run), int> _waited = new();
    private readonly int _passes;

    public BackfillResultWaits(int passes) => _passes = Math.Max(0, passes);

    /// <summary>Sets currently waiting.</summary>
    public int Waiting => _waited.Count;

    public ResultGate Check(Guid set, Guid? run, bool runStored)
    {
        var key = (set, run);
        if (run is null) { _waited.Remove(key); return ResultGate.Drop; }
        if (runStored) { _waited.Remove(key); return ResultGate.Proceed; }
        var n = _waited.GetValueOrDefault(key) + 1;
        if (n > _passes) { _waited.Remove(key); return ResultGate.Drop; }
        _waited[key] = n;
        return ResultGate.Wait;
    }

    /// <summary>Forgets the sets no longer listed (their manifests left the lookback).</summary>
    public void Retain(IEnumerable<(Guid Set, Guid? Run)> listed)
    {
        var keep = listed.ToHashSet();
        foreach (var key in _waited.Keys.Where(k => !keep.Contains(k)).ToList()) _waited.Remove(key);
    }
}
