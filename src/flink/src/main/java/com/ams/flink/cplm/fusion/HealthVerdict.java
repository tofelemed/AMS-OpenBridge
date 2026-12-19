package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.health.HealthEffects;
import com.ams.flink.cplm.structure.CauseRules;
import com.ams.flink.cplm.structure.PairAssessment;

/**
 * CHG-303 (H2.2): the fusion stage's health hooks beyond the two it always had (a failed PV excludes the window, a
 * limited lane is flagged - both now read across the window through {@link HealthLanes}). Each is a no-op unless the
 * lanes are an H2 window reading, which the fusion job passes only when the loop's switch is ENFORCE: a loop in
 * watch-only, or with no device linked, is fused exactly as before H2.
 *
 * <ol>
 *   <li>{@link #flags}: the effect flags (positioner failed, limited by the cascade partner, not checked, function
 *       check, maintenance, no comm, short fault)</li>
 *   <li>{@link #restrict}: a failed valve positioner switches the valve families off (no valve finding; PV figures
 *       stay) - fault 1: a failed positioner used to change nothing</li>
 *   <li>{@link #finish}: the valve checks of such a window read NOT_EVALUATED (never passed or failed)</li>
 *   <li>{@link #applyToPair}: cascade cause rule 1 from the device states ({@link CauseRules#applyHealth})</li>
 * </ol>
 */
public final class HealthVerdict {
    static final String NOT_EVALUATED = "NOT_EVALUATED";
    static final String POSITIONER = "INSTRUMENT_POSITIONER_FAILED";

    private HealthVerdict() {
    }

    private static boolean active(HealthLanes h) {
        return h != null && h.windowed;
    }

    public static void flags(CplmGateResult result, HealthLanes h) {
        if (!active(h)) return;
        for (String f : HealthEffects.flags(h)) if (!result.observabilityFlags.contains(f)) result.observabilityFlags.add(f);
    }

    public static void restrict(FusionEvidence ev, CplmGateResult result, HealthLanes h) {
        if (!active(h) || !HealthEffects.positionerFails(h)) return;
        ev.stictionQualified = false;
        ev.geometrySelectable = false;
        result.familyDisqualifiers.add("stiction:" + POSITIONER);
        result.familyDisqualifiers.add("geometry:" + POSITIONER);
    }

    public static CplmGateResult finish(CplmGateResult result, HealthLanes h) {
        if (!active(h) || !HealthEffects.positionerFails(h)) return result;
        if (result.diagnosis != null && result.diagnosis.startsWith("EXCLUDED_")) return result;
        result.gate7Status = NOT_EVALUATED;
        result.gate8Status = NOT_EVALUATED;
        result.gate9Status = NOT_EVALUATED;
        result.gate14Status = NOT_EVALUATED;
        return result;
    }

    /** Before fusion: the pair's cause from the device states (both loops hold both devices, so both agree). */
    public static boolean applyToPair(PairAssessment pair, HealthLanes h, String loopId, long start, long end) {
        if (!active(h) || pair == null || h.mandatory) return false;   // CHG-410: watch-only - no new pair attribution
        return CauseRules.applyHealth(pair, HealthEffects.pairInput(h, loopId), start, end);
    }
}
