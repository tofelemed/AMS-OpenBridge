package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;

/**
 * CHG-457 (owner decision, 31 Dec 2026): what an oscillation and an effort finding must rest on before its score may name it
 * "suspected" (0.75) or "confirmed" (0.90). Plant and lab showed scores of 1.0 that stood on one half period, on a valve
 * that did not move, or on a movement ratio in mixed units.
 * <ul>
 *   <li>oscillation: 3 full periods (6 half-period estimates of the autocorrelation) for the full score, 2 periods =
 *       suspected at most, fewer = detected at most; and the valve must move at least the loop type's minimum
 *       ({@code G9.min_command_range_pp}), else detected at most;</li>
 *   <li>a sticking valve: the same minimum movement, or the swing held back as an oscillation would come out as a stronger
 *       valve finding. Its shape is measured on every cycle of the window, so the period count does not limit it;</li>
 *   <li>effort: valve movement over PV movement, both in % of their range (as G4). Without a usable PV range the ratio
 *       depends on the unit of the PV: detected at most;</li>
 *   <li>a valve at its limit for more than half of the window: none of them is judged; the loop is on the Saturated card,
 *       and an open event of these families stays open (cplm-api reads {@code <family>:AT_LIMIT}).</li>
 * </ul>
 * The flags of the first two are set only when they lowered the score. Constants, not configuration properties: a new property changes the
 * catalogue hash, and deployed regions would be lost at the next Flink start.
 */
final class FindingLimits {
    static final double DETECTED_MAX = 0.54;
    static final double SUSPECTED_MAX = 0.89;
    static final int HALF_PERIODS_FULL = 6;
    static final int HALF_PERIODS_SUSPECTED = 4;
    static final double AT_LIMIT_SHARE = 0.5;
    /** The movement ratio that scores 1.0. */
    static final double EFFORT_FULL_SCALE = 8.0;

    private FindingLimits() {
    }

    /**
     * Whether the declared PV range cannot be right: the standard deviation of a signal is never more than half of the range
     * it moves in. From the record's own values: sigma PV / range = (sigma OP / 100) / the scaled ratio.
     */
    static boolean pvRangeSuspect(CplmGateResult r) {
        Double scaled = r.activityRatioNorm;
        return scaled != null && scaled > 1e-12 && r.opStd / 100.0 / scaled > 0.5 + 1e-9;
    }

    /** Whether the movement ratio is measured on a usable PV range. */
    static boolean effortScaled(CplmGateResult r) {
        return r.activityRatioNorm != null && !pvRangeSuspect(r);
    }

    static double effortScore(CplmGateResult r) {
        return FusionEvidence.clamp01((effortScaled(r) ? r.activityRatioNorm : r.effortRatio) / EFFORT_FULL_SCALE);
    }

    /** Applied to the qualified families, after their class priors. */
    static void apply(FusionEvidence e, CplmGateResult r, CplmLoopDynamicsProfile profile) {
        if (pvRangeSuspect(r)) flag(r, "PV_RANGE_SUSPECT");
        if (r.saturationPct > AT_LIMIT_SHARE) {
            flag(r, "AT_LIMIT");
            r.familyDisqualifiers.add("oscillation:AT_LIMIT");
            r.familyDisqualifiers.add("effort:AT_LIMIT");
            r.familyDisqualifiers.add("stiction:AT_LIMIT");
            e.oscillationQualified = false;
            e.oscillationEvidence = false;
            e.effortQualified = false;
            e.stictionQualified = false;
            return;
        }
        boolean still = r.opRangePct < profile.opTravelFloorPct;
        if (e.oscillationQualified) {
            double periods = r.acfPeriodCandidateCount >= HALF_PERIODS_FULL ? 1.0
                    : r.acfPeriodCandidateCount >= HALF_PERIODS_SUSPECTED ? SUSPECTED_MAX : DETECTED_MAX;
            double full = e.familyOscillation;
            if (full > periods) flag(r, "FEW_PERIODS");
            if (full > DETECTED_MAX && still) {
                flag(r, "VALVE_NOT_MOVING");
                periods = DETECTED_MAX;
            }
            e.familyOscillation = Math.min(full, periods);
        }
        if (e.stictionQualified && still && e.familyStiction > DETECTED_MAX) {
            flag(r, "VALVE_NOT_MOVING");
            e.familyStiction = DETECTED_MAX;
        }
        if (e.effortQualified && e.familyEffort > DETECTED_MAX && !effortScaled(r)) {
            flag(r, "EFFORT_NOT_SCALED");
            e.familyEffort = DETECTED_MAX;
        }
    }

    private static void flag(CplmGateResult r, String name) {
        if (!r.observabilityFlags.contains(name)) r.observabilityFlags.add(name);
    }
}
