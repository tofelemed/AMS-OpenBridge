package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.List;

/**
 * CHG-363 (loop types Phase 5, item 5.5): the controlled loop of a feedforward. Its output moves on purpose with the
 * feedforward part (member signal {@code ff}, % of output), so effort is judged on the feedback part only (output minus
 * the feedforward part) and the valve shape only while the feedforward part is quiet. {@code ff_on} (optional) = 0
 * means the feedforward was switched off (its part is then 0 whatever arrives).
 */
public final class FeedforwardRules {

    private FeedforwardRules() {
    }

    static TypeAssessment evaluate(CplmLoopStructure.Membership m, List<CplmNormalizedSample> own) {
        TypeAssessment a = TypeEvaluator.base(m, own);
        a.ownJudgedShare = 1.0;
        int n = own.size(), on = 0;
        List<double[]> pairs = new ArrayList<>();                    // {op, ff}
        List<CplmNormalizedSample> withFf = new ArrayList<>();
        for (CplmNormalizedSample s : own) {
            Double ff = part(s);
            if (ff == null) continue;
            if (ff != 0.0 || !off(s)) on++;
            pairs.add(new double[]{s.op, ff});
            withFf.add(s);
        }
        a.signalShare = SplitRangeRules.share(pairs.size(), n);
        a.signalState = TypeEvaluator.signalState(a.signalShare);
        a.ffOnShare = SplitRangeRules.share(on, n);
        if (pairs.size() < RoleDefaults.MIN_PAIR_SAMPLES) {
            a.reason = "FEEDFORWARD_SIGNAL_MISSING";
            return a;
        }
        double vOp = variance(pairs, 0, false), vFb = variance(pairs, 0, true);
        a.ffExplainedShare = vOp <= 1e-12 ? 0.0 : Math.max(0.0, Math.min(1.0, 1.0 - vFb / vOp));
        a.feedbackEffortFactor = vOp <= 1e-12 ? 1.0 : Math.sqrt(vFb / vOp);
        a.ffQuietShare = TypeEvaluator.quietShare(withFf, FeedforwardRules::part, 100.0,
                TypeDefaults.FF_QUIET_BAND_PCT, TypeDefaults.FF_QUIET_HOLD_S);
        if (a.ffExplainedShare >= TypeDefaults.FF_EXPLAINED_MIN_SHARE) a.flag("FF_DRIVES_OUTPUT");
        return a;
    }

    /** The feedforward part on a sample (0 when switched off), or null when it is not usable. */
    static Double part(CplmNormalizedSample s) {
        Double ff = MemberSignals.value(s, MemberSignals.FF);
        if (ff == null) return null;
        return off(s) ? 0.0 : ff;
    }

    private static boolean off(CplmNormalizedSample s) {
        Double f = MemberSignals.value(s, MemberSignals.FF_ON);
        return f != null && f < TypeDefaults.SELECTED_THRESHOLD;
    }

    /** Population variance of the output (feedback = output minus the feedforward part when {@code feedback}). */
    static double variance(List<double[]> pairs, int unused, boolean feedback) {
        double sum = 0, sq = 0;
        for (double[] p : pairs) {
            double x = feedback ? p[0] - p[1] : p[0];
            sum += x;
            sq += x * x;
        }
        double mean = sum / pairs.size();
        return Math.max(0.0, sq / pairs.size() - mean * mean);
    }
}
