package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.List;
import java.util.Map;

/**
 * CHG-362 (loop types Phase 5, item 5.4) with R02 section 11 (CHG-405 / CHG-409, items H7 + L4): an override (selector)
 * candidate's window. Controller attribution is suppressed for a controller that is not selected - it shows error and its
 * output tracks the selected one by design: never a fault, never tuning blame. Physical evidence is kept:
 *
 * <ul>
 *   <li>controller: judged only while selected (member signal {@code sel} >= 0.5): not selected for more than 30 % of the
 *       window = excluded NOT_SELECTED; otherwise its control error is re-judged on the selected samples and the window
 *       checks need selected >= 90 % (a sample with no usable flag is not known to be selected, R02 D08);</li>
 *   <li>shared actuator ({@link OverrideActuator}): judged ONCE, on the first candidate by loop id, whichever controller is
 *       selected - its valve position against the applied selected command (E11: 35 - min(60, 40) = -5 pp);</li>
 *   <li>selector (L4): switches, switches per hour, dwell; OVERRIDE_SELECTOR_CHATTER at
 *       {@code selector_chatter_switches_per_hour};</li>
 *   <li>an unselected candidate whose PV is invalid keeps that visible (OVERRIDE_UNSELECTED_PV_INVALID, T23): a readiness
 *       issue for when its constraint is next approached.</li>
 * </ul>
 */
public final class OverrideRules {

    private OverrideRules() {
    }

    static TypeAssessment evaluate(String loopId, CplmLoopStructure.Membership m, List<CplmNormalizedSample> own,
                                   Map<String, List<CplmNormalizedSample>> peersById, long start, long end,
                                   double goodErrorBand, CplmLoopDynamicsProfile profile) {
        TypeAssessment a = TypeEvaluator.base(m, own);
        a.selector = m.selector;
        int n = own.size(), sel = 0, not = 0, masked = 0, good = 0, notBad = 0;
        for (CplmNormalizedSample s : own) {
            Double f = MemberSignals.value(s, MemberSignals.SEL);
            if (f == null) continue;
            if (f >= TypeDefaults.SELECTED_THRESHOLD) {
                sel++;
                if (!s.isGoodQuality()) continue;
                masked++;
                if (Math.abs(s.sp - s.pv) <= goodErrorBand) good++;
            } else {
                not++;
                if (!s.isGoodQuality() || !Double.isFinite(s.pv)) notBad++;
            }
        }
        a.selectedShare = SplitRangeRules.share(sel, n);
        a.notSelectedShare = SplitRangeRules.share(not, n);
        a.selectedUnknownShare = SplitRangeRules.share(n - sel - not, n);
        a.signalShare = SplitRangeRules.share(sel + not, n);
        a.signalState = TypeEvaluator.signalState(a.signalShare);
        a.ownJudgedShare = 1.0 - a.notSelectedShare;
        if (a.ownJudgedShare < RoleDefaults.ROLE_JUDGED_MIN_SHARE) {
            a.ownExclusion = "NOT_SELECTED";
            String other = TypeEvaluator.partner(m, "CANDIDATE");
            a.reason = other == null ? "OTHER_CONTROLLER_SELECTED" : "SELECTED:" + other;
        }
        if (not > 0) {
            a.ownMaskedSamples = masked;
            if (masked > 0) a.ownMaskedGoodErrorPct = (double) good / masked;
            a.unselectedPvInvalidShare = (double) notBad / not;
            if (a.unselectedPvInvalidShare >= RoleDefaults.INSTRUMENT_BAD_SHARE) a.flag("OVERRIDE_UNSELECTED_PV_INVALID");
        }
        if (not > 0 && sel > 0) a.flag("OVERRIDE_SWITCHED");
        selectorSwitches(a, own, start, end);
        OverrideActuator.judge(a, loopId, m, own, peersById, profile);
        return a;
    }

    /** L4: switches between selected and not selected (unknown samples skipped), their rate and the completed runs' dwell. */
    static void selectorSwitches(TypeAssessment a, List<CplmNormalizedSample> own, long start, long end) {
        Boolean last = null;
        long runStart = Long.MIN_VALUE;
        int switches = 0, runs = 0;
        double minDwell = Double.POSITIVE_INFINITY, sumDwell = 0;
        for (CplmNormalizedSample s : own) {
            Double f = MemberSignals.value(s, MemberSignals.SEL);
            if (f == null) continue;
            boolean selected = f >= TypeDefaults.SELECTED_THRESHOLD;
            if (last != null && last != selected) {
                if (switches > 0) {                                   // a run bounded by two switches: its dwell is known
                    double d = (s.eventTsMs - runStart) / 1000.0;
                    minDwell = Math.min(minDwell, d);
                    sumDwell += d;
                    runs++;
                }
                switches++;
                runStart = s.eventTsMs;
            }
            last = selected;
        }
        if (last == null) return;
        a.selectorSwitches = switches;
        a.switchesPerHour = switches / (Math.max(end - start, 1L) / 3_600_000.0);
        if (runs > 0) {
            a.minDwellS = minDwell;
            a.meanDwellS = sumDwell / runs;
        }
        if (a.switchesPerHour >= TypeDefaults.SELECTOR_CHATTER_SWITCHES_PER_HOUR) a.flag("OVERRIDE_SELECTOR_CHATTER");
    }
}
