namespace Traverse.CplmApi.Services;

/// <summary>How a gate verdict relates to an episode.</summary>
public enum ResultClass
{
    /// <summary>A banded fault verdict (DETECTED_/CLASSIFIED_/SUSPECTED_/CONFIRMED_ family).</summary>
    Fault,
    /// <summary>An EVALUABLE window in which no fault family qualified (INSUFFICIENT_EVIDENCE, NO_CALL).</summary>
    Clear,
    /// <summary>The window could not be judged (EXCLUDED_*, INSUFFICIENT_DATA, no diagnosis).</summary>
    Unobservable,
    /// <summary>CHG-343: EXCLUDED_COUNTED_ON_PARTNER - this loop's problem is counted on its cascade partner (one problem per
    /// pair); never a standalone loop's verdict. CHG-422 (SME review R02 16): an open episode of this loop stays OPEN and is
    /// linked to the partner's issue - a competing finding does not prove the old one recovered.</summary>
    CountedOnPartner,
}

/// <summary>CHG-033: Escalate = an Extend whose severity band rose (LOW &lt; MEDIUM &lt; HIGH) - the material change an evidence capture is taken on.</summary>
public enum TransitionKind { Ignore, Open, Extend, Observe, MarkUnobservable, Close, CloseAndOpen, Escalate }

/// <summary>The durable state of one episode row (analytics.cplm_event_frames).</summary>
public sealed record FrameState(
    string Family,
    DateTime OpenedAt,
    DateTime? ClosedAt,
    string PeakDiagnosis,
    double PeakConfidence,
    string? LastDiagnosis,
    double? LastConfidence,
    string? Severity,
    int WindowCount,
    /// <summary>OBSERVED | UNOBSERVABLE — whether the newest result could judge the loop at all.</summary>
    string AvailabilityState,
    /// <summary>OPEN | CLOSED — whether the condition is still standing.</summary>
    string ConditionState,
    /// <summary>Union of the qualified support the episode rests on, in ms (overlaps counted once).</summary>
    long QualifiedSupportMs,
    /// <summary>End of the support covered so far.</summary>
    DateTime? SupportUntil,
    int ResultRevision,
    string? CloseReason = null,
    /// <summary>CHG-034: a fault family seen instead of ours, not yet settled; it takes over after FamilyChangeWindows consecutive windows.</summary>
    string? CandidateFamily = null,
    int CandidateWindows = 0,
    /// <summary>CHG-343: the cascade pair problem this episode is counted for (set from the verdicts that open / extend it);
    /// null for every standalone episode.</summary>
    PairStamp? Pair = null,
    /// <summary>CHG-422 (R02 16): the loop the finding moved to (cascade.counted_on_loop_id) while this episode stays open;
    /// null when it did not move.</summary>
    string? LinkedLoopId = null,
    /// <summary>CHG-456: end of the window counted last in WindowCount; the next one counted starts at or after it. Null on an
    /// episode stored before the column: it counts on from SupportUntil.</summary>
    DateTime? CountedUntil = null);

/// <summary>What the lifecycle needs from one fused verdict.</summary>
public sealed record GateVerdict(
    string LoopId,
    string WindowKind,
    string? Diagnosis,
    double Confidence,
    string? Severity,
    DateTime WindowStart,
    DateTime WindowEnd,
    /// <summary>The support this result actually rests on (accepted samples × period, bounded by the window).</summary>
    long QualifiedSupportMs,
    /// <summary>Seconds of qualified support a contrary result needs before it may close an episode; 0 = legacy (any).</summary>
    double RecoverySupportS,
    int ResultRevision,
    string? CalculationVersion,
    string? DynamicsProfileVersion,
    /// <summary>CHG-033: the fused verdict's method runs (every gate); what a transition captures. Null on pre-v2.5 payloads.</summary>
    IReadOnlyList<Guid>? MethodRunIds = null,
    /// <summary>CHG-343: set only when the verdict's cascade object has a pair problem counted on THIS loop.</summary>
    PairStamp? Pair = null,
    /// <summary>CHG-422: the window's total OP-command travel (op_travel, % points); null = not calculated. A valve episode's
    /// recovery needs movement (R02 16, T44).</summary>
    double? OpTravel = null,
    /// <summary>CHG-422: the partner the window's problem is counted on (cascade.counted_on_loop_id).</summary>
    string? CountedOnLoopId = null,
    /// <summary>CHG-422: family_disqualifiers ("stiction:NOT_APPLICABLE_FOR_ROLE", ...): a structural reason disproves a claim.</summary>
    IReadOnlyList<string>? Disqualifiers = null);

public sealed record Transition(TransitionKind Kind, FrameState? Frame, string Reason, FrameState? Closed = null);

/// <summary>
/// v2.5 Task 1F.1 (spec v6 R10; NR-029, NR-030) — the event-frame lifecycle as a pure function
/// of (open frame, verdict). Frames are keyed on the fault FAMILY: DETECTED → SUSPECTED →
/// CONFIRMED of one family is one episode whose confidence grew.
///
/// Availability and condition are tracked SEPARATELY: a window the engine could not judge
/// (EXCLUDED_*, INSUFFICIENT_DATA) marks the frame UNOBSERVABLE and leaves the condition OPEN —
/// a loop whose data went bad has not recovered. Only an evaluable, fault-free result resting
/// on at least <see cref="GateVerdict.RecoverySupportS"/> of qualified support closes it.
/// Overlapping windows add only their non-overlapping support, and the window count rises only with a
/// window that starts at or after the end of the one counted last, so a sliding window reported every
/// 15 minutes cannot inflate persistence (CHG-456: it was compared with the support covered so far, which
/// moves with every result, so the count of a running episode stayed 1).
/// </summary>
public static class EventFrameLifecycle
{
    /// <summary>CHG-034: consecutive windows a different fault family must hold before the episode changes hands (Marun flipped
    /// families window to window: 348 FAMILY_CHANGED closes a day, each one an evidence capture). 3 windows = 45 minutes.
    /// Consecutive FAULT windows: an unjudged window (EXCLUDED_*, INSUFFICIENT_DATA) or a clear one without enough
    /// support neither counts nor resets the candidate; only the episode's own family resets it.</summary>
    public const int FamilyChangeWindows = 3;

    /// <summary>CHG-343: the close reason of an episode whose loop became the affected loop of a pair problem. CHG-422: no longer
    /// a close reason (the episode stays open, linked); kept for the episodes closed before.</summary>
    public const string CountedOnPartnerReason = "COUNTED_ON_PARTNER";
    /// <summary>CHG-422 (R02 16, T43): a later structural explanation disproved the claim - a diagnostic correction, not a recovery.</summary>
    public const string DiagnosisCorrectedReason = "DIAGNOSIS_CORRECTED";
    /// <summary>CHG-422 (R02 16): the device behind the finding was replaced / decommissioned - applicability ended, not a recovery.</summary>
    public const string DeviceReplacedReason = "DEVICE_REPLACED", DeviceDecommissionedReason = "DEVICE_DECOMMISSIONED";
    /// <summary>The valve (final element) family: its recovery needs command movement.</summary>
    public const string ValveFamily = "FINAL_ELEMENT_NONLINEARITY";
    /// <summary>CHG-422 (R02 16, T44): the least total OP-command travel (% points) a window needs to show a valve recovered -
    /// without movement a sticking valve cannot show it is free.</summary>
    public const double ValveRecoveryMinTravelPp = 2.0;

    /// <summary>Whether an episode family is the valve's (the pre-v2.5 STICTION family included).</summary>
    public static bool IsValve(string family) => family is ValveFamily or "STICTION";

    /// <summary>The engine's family keys of family_disqualifiers, per episode family.</summary>
    private static readonly Dictionary<string, string[]> DisqualifierKeys = new(StringComparer.Ordinal)
    {
        [ValveFamily] = new[] { "stiction", "geometry" },
        ["STICTION"] = new[] { "stiction" },
        ["OSCILLATION"] = new[] { "oscillation" },
        ["EXCESSIVE_EFFORT"] = new[] { "effort" },
    };

    /// <summary>
    /// CHG-422 (T43): the structural reason in <paramref name="disqualifiers"/> that disproves an episode of <paramref name="family"/>:
    /// NOT_APPLICABLE_FOR_ROLE (a confirmed structure says the check does not apply to this loop, e.g. no valve on a master) or
    /// any CORRECTED_* reason an engine rule adds (e.g. CORRECTED_SPLIT_GAP: a verified intentional split-range gap). A role mask
    /// or a missing input only makes the window unjudgeable - never a correction. Null when none.
    /// </summary>
    public static string? CorrectionReason(string family, IReadOnlyList<string>? disqualifiers)
    {
        if (disqualifiers is null || !DisqualifierKeys.TryGetValue(family, out var keys)) return null;
        foreach (var d in disqualifiers)
        {
            var cut = d.IndexOf(':');
            if (cut <= 0 || !keys.Contains(d[..cut])) continue;
            var reason = d[(cut + 1)..];
            if (reason == "NOT_APPLICABLE_FOR_ROLE" || reason.StartsWith("CORRECTED_", StringComparison.Ordinal)) return reason;
        }
        return null;
    }

    /// <summary>CHG-457: the engine did not judge this family because the valve stood at its limit for most of the window
    /// (family_disqualifiers "oscillation:AT_LIMIT") - no finding, but no proof of a recovery either.</summary>
    private static bool AtLimit(string family, IReadOnlyList<string>? disqualifiers) =>
        disqualifiers is not null && DisqualifierKeys.TryGetValue(family, out var keys)
        && keys.Any(k => disqualifiers.Contains(k + ":AT_LIMIT"));

    /// <summary>CHG-422 (T44): whether the window moved the command enough to show a valve recovery (null travel = no).</summary>
    public static bool Excited(GateVerdict v) => v.OpTravel is { } t && t >= ValveRecoveryMinTravelPp;

    /// <summary>
    /// CHG-422 (R02 16): ends an open episode because its device was replaced or decommissioned at <paramref name="at"/> - an
    /// administrative end of applicability with that reason, distinct from a proven recovery.
    /// </summary>
    public static Transition EndApplicability(FrameState open, DateTime at, string reason) =>
        new(TransitionKind.Close, open with
        {
            ClosedAt = at, ConditionState = "CLOSED", CloseReason = reason, CandidateFamily = null, CandidateWindows = 0,
        }, reason);

    public static ResultClass Classify(string? diagnosis)
    {
        if (string.IsNullOrWhiteSpace(diagnosis)) return ResultClass.Unobservable;
        if (diagnosis == "EXCLUDED_COUNTED_ON_PARTNER") return ResultClass.CountedOnPartner;   // CHG-343
        if (diagnosis.StartsWith("EXCLUDED", StringComparison.Ordinal) || diagnosis == "INSUFFICIENT_DATA")
            return ResultClass.Unobservable;
        if (diagnosis is "INSUFFICIENT_EVIDENCE" or "NO_CALL") return ResultClass.Clear;
        return ResultClass.Fault;
    }

    /// <summary>Strips the DETECTED_/CLASSIFIED_/SUSPECTED_/CONFIRMED_ band prefix, leaving the fault family.</summary>
    public static string FamilyOf(string diagnosis)
    {
        foreach (var band in new[] { "CONFIRMED_", "SUSPECTED_", "DETECTED_", "CLASSIFIED_" })
            if (diagnosis.StartsWith(band, StringComparison.Ordinal))
                return diagnosis[band.Length..];
        return diagnosis;
    }

    /// <summary>CHG-033: LOW &lt; MEDIUM &lt; HIGH; null or an unknown band ranks lowest.</summary>
    public static int BandRank(string? severity) =>
        severity?.Trim().ToUpperInvariant() switch { "LOW" => 1, "MEDIUM" => 2, "HIGH" => 3, _ => 0 };

    public static Transition Apply(FrameState? open, GateVerdict v) => Apply(open, v, FamilyChangeWindows);

    public static Transition Apply(FrameState? open, GateVerdict v, int familyChangeWindows) => Apply(open, v, familyChangeWindows, null);

    /// <param name="lastClosedAt">CHG-425 (R02 15.5, item L6): when the loop's newest episode of this window kind closed; a fault
    /// verdict for a window that ended at or before it (a duplicate delivery, a re-fired or replayed window) opens nothing.</param>
    public static Transition Apply(FrameState? open, GateVerdict v, int familyChangeWindows, DateTime? lastClosedAt)
    {
        var cls = Classify(v.Diagnosis);
        // CHG-422 (T43): later evidence disproved the claim - corrected, with its history kept, not recovered
        if (open is not null && cls != ResultClass.CountedOnPartner
            && !(cls == ResultClass.Fault && FamilyOf(v.Diagnosis!) == open.Family)
            && CorrectionReason(open.Family, v.Disqualifiers) is not null)
            return cls == ResultClass.Fault   // a believed other family opens at once; the corrected claim is never "changed"
                ? new Transition(TransitionKind.CloseAndOpen, Open(FamilyOf(v.Diagnosis!), v), DiagnosisCorrectedReason,
                    Closed: Close(open, v, DiagnosisCorrectedReason))
                : new Transition(TransitionKind.Close, Close(open, v, DiagnosisCorrectedReason), DiagnosisCorrectedReason);
        switch (cls)
        {
            case ResultClass.Unobservable:
                if (open is null) return new Transition(TransitionKind.Ignore, null, "NO_OPEN_FRAME");
                return new Transition(TransitionKind.MarkUnobservable, open with
                {
                    AvailabilityState = "UNOBSERVABLE",
                    LastDiagnosis = v.Diagnosis,
                    LastConfidence = v.Confidence,
                    ResultRevision = v.ResultRevision,
                }, "EVIDENCE_MISSING");

            case ResultClass.CountedOnPartner:   // CHG-343 / CHG-422: counted on the partner; this episode stays open, linked to it
                if (open is null) return new Transition(TransitionKind.Ignore, null, "NO_OPEN_FRAME");
                return new Transition(TransitionKind.Observe, open with
                {
                    AvailabilityState = "OBSERVED",
                    LastDiagnosis = v.Diagnosis,
                    LastConfidence = v.Confidence,
                    ResultRevision = v.ResultRevision,
                    LinkedLoopId = v.CountedOnLoopId ?? open.LinkedLoopId,
                }, "LINKED_TO_PARTNER");

            case ResultClass.Clear:
            {
                if (open is null) return new Transition(TransitionKind.Ignore, null, "NO_OPEN_FRAME");
                bool enough = v.QualifiedSupportMs >= (long)(v.RecoverySupportS * 1000.0);
                if (!enough)
                {
                    return new Transition(TransitionKind.Observe, open with
                    {
                        AvailabilityState = "OBSERVED",
                        LastDiagnosis = v.Diagnosis,
                        LastConfidence = v.Confidence,
                        ResultRevision = v.ResultRevision,
                    }, "CLEAR_INSUFFICIENT_SUPPORT");
                }
                // CHG-422 (R02 16, T44): a valve shows it recovered only while the command moves; no movement keeps it open.
                // CHG-457: the same for an oscillation or effort episode while the valve stands at its limit
                var atLimit = AtLimit(open.Family, v.Disqualifiers);
                if (atLimit || (IsValve(open.Family) && !Excited(v)))
                    return new Transition(TransitionKind.Observe, open with
                    {
                        AvailabilityState = "OBSERVED",
                        LastDiagnosis = v.Diagnosis,
                        LastConfidence = v.Confidence,
                        ResultRevision = v.ResultRevision,
                    }, atLimit ? "CLEAR_AT_LIMIT" : "CLEAR_NO_EXCITATION");
                return new Transition(TransitionKind.Close, Close(open, v, "RECOVERED"), "RECOVERED");
            }

            default:
            {
                var family = FamilyOf(v.Diagnosis!);
                if (open is null && lastClosedAt is { } closed && v.WindowEnd <= closed)
                    return new Transition(TransitionKind.Ignore, null, "STALE_WINDOW");   // CHG-425: no duplicate episode
                if (open is null)
                    return new Transition(TransitionKind.Open, Open(family, v), "OPENED");
                var kind = BandRank(v.Severity) > BandRank(open.Severity) ? TransitionKind.Escalate : TransitionKind.Extend;
                if (open.Family != family)
                {
                    // CHG-034: a different family is a candidate until it has held for familyChangeWindows windows in a row
                    var held = open.CandidateFamily == family ? open.CandidateWindows + 1 : 1;
                    if (held >= Math.Max(1, familyChangeWindows))
                        return new Transition(TransitionKind.CloseAndOpen, Open(family, v), "FAMILY_CHANGED",
                            Closed: Close(open, v, "FAMILY_CHANGED"));
                    // the episode's own family alone may escalate or move its severity: a family not yet believed does neither
                    var pending = Extend(open, v, peakEligible: false) with { CandidateFamily = family, CandidateWindows = held, Severity = open.Severity, Pair = open.Pair };
                    return new Transition(TransitionKind.Extend, pending, "FAMILY_CANDIDATE");
                }
                // CHG-343: a verdict of the episode's own family that carries a pair problem stamps it; one without keeps the stamp
                // CHG-422: the finding is back on this loop - the link to the partner no longer holds
                var extended = Extend(open, v, peakEligible: true) with
                {
                    CandidateFamily = null, CandidateWindows = 0, Pair = v.Pair ?? open.Pair, LinkedLoopId = null,
                };
                return new Transition(kind, extended, kind == TransitionKind.Escalate ? "ESCALATED" : "EXTENDED");
            }
        }
    }

    private static FrameState Open(string family, GateVerdict v) => new(
        family, v.WindowEnd, null, v.Diagnosis!, v.Confidence, v.Diagnosis, v.Confidence, v.Severity, 1,
        "OBSERVED", "OPEN", Math.Max(0, v.QualifiedSupportMs), v.WindowEnd, v.ResultRevision, Pair: v.Pair,
        CountedUntil: v.WindowEnd);

    private static FrameState Close(FrameState open, GateVerdict v, string reason) => open with
    {
        ClosedAt = v.WindowEnd,
        ConditionState = "CLOSED",
        AvailabilityState = "OBSERVED",
        LastDiagnosis = v.Diagnosis,
        LastConfidence = v.Confidence,
        ResultRevision = v.ResultRevision,
        CloseReason = reason,
        CandidateFamily = null,
        CandidateWindows = 0,
    };

    private static FrameState Extend(FrameState open, GateVerdict v, bool peakEligible = true)
    {
        // Support union: only the part of this window past what the episode already covers.
        var coveredUntil = open.SupportUntil ?? v.WindowStart;
        var newFrom = v.WindowStart > coveredUntil ? v.WindowStart : coveredUntil;
        long added = v.WindowEnd > newFrom ? (long)(v.WindowEnd - newFrom).TotalMilliseconds : 0;
        // A window's own support may be less than its span (rejected samples): scale the addition.
        double spanMs = Math.Max(1, (v.WindowEnd - v.WindowStart).TotalMilliseconds);
        double fraction = Math.Min(1.0, Math.Max(0.0, v.QualifiedSupportMs / spanMs));
        added = (long)Math.Round(added * fraction);
        var counted = open.CountedUntil ?? open.SupportUntil;   // an episode stored before CHG-456 counts on from now
        bool disjoint = counted is null || v.WindowStart >= counted;
        bool peakUp = peakEligible && v.Confidence > open.PeakConfidence;   // a candidate family's verdict never becomes this episode's peak
        return open with
        {
            PeakDiagnosis = peakUp ? v.Diagnosis! : open.PeakDiagnosis,
            PeakConfidence = peakUp ? v.Confidence : open.PeakConfidence,
            LastDiagnosis = v.Diagnosis,
            LastConfidence = v.Confidence,
            Severity = v.Severity ?? open.Severity,
            WindowCount = open.WindowCount + (disjoint ? 1 : 0),
            CountedUntil = disjoint ? v.WindowEnd : counted,
            AvailabilityState = "OBSERVED",
            ConditionState = "OPEN",
            QualifiedSupportMs = open.QualifiedSupportMs + added,
            SupportUntil = open.SupportUntil is null || v.WindowEnd > open.SupportUntil ? v.WindowEnd : open.SupportUntil,
            ResultRevision = v.ResultRevision,
        };
    }
}
