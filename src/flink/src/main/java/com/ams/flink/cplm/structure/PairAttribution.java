package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;

import java.util.regex.Pattern;

/**
 * CHG-270 (loop types Phase 2, item 2.7): one problem per pair in the verdict. Runs after the persistence step
 * (FusionStep), on the verdict of a cascade member whose pair HAS a problem ({@link PairAssessment#problemExists}). Both
 * loops' records carry the same cause and the same {@link PairAssessment#countedOnLoopId}, so exactly one of them is
 * counted:
 *
 * <ul>
 *   <li>the AFFECTED loop: a banded finding becomes {@code EXCLUDED_COUNTED_ON_PARTNER} (its own diagnosis kept in
 *       {@code cascade.own_diagnosis}); every existing count, KPI and event frame treats an EXCLUDED_* verdict as "not
 *       judged", so it is never counted twice</li>
 *   <li>the COUNTED loop: a banded finding stays as it is; a clear window (NO_CALL / INSUFFICIENT_EVIDENCE) gets the pair's
 *       finding at the lowest band, {@code DETECTED_<label>}, so the problem is counted somewhere; an excluded window is
 *       left as it is</li>
 *   <li>INSTRUMENT (cause rule 1, no control claim): the control verdict of each loop whose measurement failed becomes
 *       {@code EXCLUDED_INSTRUMENT_HEALTH}. R02 H1 (CHG-390, T38): an instrument fault inhibits only what uses that
 *       signal - with a bad MASTER PV the slave's own finding stays (flag {@code PAIR_UPSTREAM_DEMAND_NOT_VALID}: its
 *       local tracking is judged, the demand it tracks is not valid); with a bad SLAVE PV the master's finding is a
 *       symptom of it and is counted on the partner, as before. The pair's independent issue (a finding that does not use
 *       the failed signal, {@link PairAssessment#independentCause}) is counted on its own loop: two faults, two issues.</li>
 * </ul>
 *
 * R02 M2 (CHG-395): "slave at a limit or not following" is an observation, so its finding on a clear window is labelled
 * {@code SLAVE_AT_LIMIT_OR_NOT_FOLLOWING} (was SLAVE_CAPACITY, a named cause).
 *
 * The family history (persistence) is untouched: it keeps each loop's own family.
 */
public final class PairAttribution {
    private static final Pattern BANDED = Pattern.compile("^(DETECTED|CLASSIFIED|SUSPECTED|CONFIRMED)_.*");

    private PairAttribution() {
    }

    /** The diagnosis label of a pair cause found on a clear window. */
    public static String label(CauseRules.Cause c) {
        switch (c) {
            case SLAVE_VALVE: return "FINAL_ELEMENT_NONLINEARITY";
            case SLAVE_CYCLES:
            case MASTER_TUNING_OR_DISTURBANCE: return "OSCILLATION";
            case SLAVE_LIMITED_OR_NOT_FOLLOWING: return "SLAVE_AT_LIMIT_OR_NOT_FOLLOWING";   // R02 M2: an observation
            case TOO_CLOSE_IN_SPEED: return "CASCADE_SPEED_RATIO";
            default: return "PAIR_PROBLEM";
        }
    }

    public static CplmGateResult apply(CplmGateResult r) {
        PairAssessment p = r == null ? null : r.cascade;
        if (p == null || !p.problemExists || p.countedOnLoopId == null || r.loopId == null) return r;
        CauseRules.Cause cause;
        try {
            cause = CauseRules.Cause.valueOf(p.cause);
        } catch (RuntimeException e) {
            return r;
        }
        String d = r.diagnosis == null ? "" : r.diagnosis;
        boolean banded = BANDED.matcher(d).matches();
        boolean clear = "NO_CALL".equals(d) || "INSUFFICIENT_EVIDENCE".equals(d);
        boolean counted = p.countedOnLoopId.equalsIgnoreCase(r.loopId);
        if (cause == CauseRules.Cause.INSTRUMENT) return instrument(r, p, d, banded, clear);
        if (!counted) {
            if (!banded) return r;
            p.ownDiagnosis = d;
            r.diagnosis = "EXCLUDED_COUNTED_ON_PARTNER";
            r.gate15Status = RoleVerdict.NA;
            r.severity = "LOW";
            r.recommendation = "Counted once, on " + p.countedOnLoopId + ": " + p.causeReason + ".";
            RoleVerdict.flag(r, "PAIR_AFFECTED");
            return r;
        }
        RoleVerdict.flag(r, "PAIR_CAUSE");
        if ("OSCILLATION".equals(label(cause)) && r.observabilityFlags.contains("AT_LIMIT")) return r;   // CHG-457: not judged
        return clear ? finding(r, p, d, cause, p.causeReason) : r;             // banded: kept; excluded: left as it is
    }

    /** A clear counted window gets the pair's finding at the lowest band. */
    private static CplmGateResult finding(CplmGateResult r, PairAssessment p, String d, CauseRules.Cause cause, String reason) {
        p.ownDiagnosis = d;
        r.diagnosis = "DETECTED_" + label(cause);
        r.gate15Status = "DETECTED";
        r.severity = "LOW";
        r.confidence = Math.max(r.confidence, 0.35);
        r.recommendation = "Pair finding: " + reason + ".";
        RoleVerdict.flag(r, "PAIR_FINDING");
        return r;
    }

    /** R02 H1 (CHG-390): an instrument cause inhibits only the loops and the checks that use the failed signal. */
    private static CplmGateResult instrument(CplmGateResult r, PairAssessment p, String d, boolean banded, boolean clear) {
        boolean independentHere = p.independentCause != null && p.independentCauseLoopId != null
                && p.independentCauseLoopId.equalsIgnoreCase(r.loopId);
        if (failed(p, r.loopId)) {
            if (independentHere) RoleVerdict.flag(r, "PAIR_INDEPENDENT_ISSUE");
            if (!banded && !clear) return r;
            p.ownDiagnosis = d;
            r.diagnosis = "EXCLUDED_INSTRUMENT_HEALTH";
            r.gate15Status = "INSUFFICIENT_EVIDENCE";
            r.severity = "LOW";
            r.confidence = 0;
            r.recommendation = "Check the transmitter: " + p.causeReason + ". No control finding is made on this pair."
                    + (independentHere ? " Also: " + p.independentCauseReason + "." : "");
            RoleVerdict.flag(r, "PAIR_INSTRUMENT");
            return r;
        }
        boolean slave = p.slaveLoopId != null && p.slaveLoopId.equalsIgnoreCase(r.loopId);
        RoleVerdict.flag(r, "PAIR_PARTNER_INSTRUMENT");
        if (slave) RoleVerdict.flag(r, "PAIR_UPSTREAM_DEMAND_NOT_VALID");          // a bad master PV: the slave's own finding stays
        if (independentHere) {
            CauseRules.Cause ind;
            try {
                ind = CauseRules.Cause.valueOf(p.independentCause);
            } catch (RuntimeException e) {
                return r;
            }
            RoleVerdict.flag(r, "PAIR_INDEPENDENT_ISSUE");
            return clear ? finding(r, p, d, ind, p.independentCauseReason) : r;
        }
        if (slave || !banded) return r;
        // a bad slave PV: the master's finding is its symptom, counted on the partner (one physical issue)
        p.ownDiagnosis = d;
        r.diagnosis = "EXCLUDED_COUNTED_ON_PARTNER";
        r.gate15Status = RoleVerdict.NA;
        r.severity = "LOW";
        r.recommendation = "Counted once, on " + p.countedOnLoopId + ": " + p.causeReason + ".";
        RoleVerdict.flag(r, "PAIR_AFFECTED");
        return r;
    }

    /** Whether this loop's own measurement (or positioner) failed: the pair's instrument loops, or the counted one before R02. */
    static boolean failed(PairAssessment p, String loopId) {
        if (p.instrumentLoopIds != null && p.instrumentLoopIds.length > 0) {
            for (String l : p.instrumentLoopIds) if (l != null && l.equalsIgnoreCase(loopId)) return true;
            return false;
        }
        String bad = p.causeLoopId != null ? p.causeLoopId : p.countedOnLoopId;
        return bad != null && bad.equalsIgnoreCase(loopId);
    }
}
