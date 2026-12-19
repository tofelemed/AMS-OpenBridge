package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.List;

/**
 * CHG-362 (loop types Phase 5, item 5.4): an override (selector) candidate's window. A controller that is not selected
 * shows error and its output tracks the selected one by design: that is never a fault and never "manual". It is judged
 * only while selected (member signal {@code sel} >= 0.5): not selected for more than 30 % of the window = excluded
 * NOT_SELECTED; otherwise its control error is re-judged on the selected samples and the window checks need selected
 * >= 90 %. Samples without a usable flag are judged as today.
 */
public final class OverrideRules {

    private OverrideRules() {
    }

    static TypeAssessment evaluate(CplmLoopStructure.Membership m, List<CplmNormalizedSample> own, double goodErrorBand) {
        TypeAssessment a = TypeEvaluator.base(m, own);
        a.selector = m.selector;
        int n = own.size(), sel = 0, not = 0, masked = 0, good = 0;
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
        }
        if (not > 0 && sel > 0) a.flag("OVERRIDE_SWITCHED");
        return a;
    }
}
