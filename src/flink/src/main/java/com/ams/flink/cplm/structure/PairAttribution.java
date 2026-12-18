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
 *   <li>INSTRUMENT (cause rule 1, no control claim): the counted loop's control verdict becomes
 *       {@code EXCLUDED_INSTRUMENT_HEALTH}; the affected loop's finding is counted on the partner</li>
 * </ul>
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
            case SLAVE_LIMITED_OR_NOT_FOLLOWING: return "SLAVE_CAPACITY";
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
        if (cause == CauseRules.Cause.INSTRUMENT) {
            if (!banded && !clear) return r;
            p.ownDiagnosis = d;
            r.diagnosis = "EXCLUDED_INSTRUMENT_HEALTH";
            r.gate15Status = "INSUFFICIENT_EVIDENCE";
            r.severity = "LOW";
            r.confidence = 0;
            r.recommendation = "Check the transmitter: " + p.causeReason + ". No control finding is made on this pair.";
            RoleVerdict.flag(r, "PAIR_INSTRUMENT");
            return r;
        }
        RoleVerdict.flag(r, "PAIR_CAUSE");
        if (!clear) return r;                                                  // banded: kept; excluded: left as it is
        p.ownDiagnosis = d;
        r.diagnosis = "DETECTED_" + label(cause);
        r.gate15Status = "DETECTED";
        r.severity = "LOW";
        r.confidence = Math.max(r.confidence, 0.35);
        r.recommendation = "Pair finding: " + p.causeReason + ".";
        RoleVerdict.flag(r, "PAIR_FINDING");
        return r;
    }
}
