package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.List;

/**
 * CHG-363 (loop types Phase 5, item 5.5): the controlled loop of a feedforward. Its output moves on purpose with the
 * feedforward part (member signal {@code ff}, % of output), so effort is judged on the feedback part only (output minus
 * the feedforward part) and the valve shape only while the feedforward part is quiet. {@code ff_on} (optional) = 0
 * means the feedforward was switched off (its part is then 0 whatever arrives).
 *
 * R02 sections 8 + 12.4 (CHG-406, item M11): samples with the output clipped at a limit (the profile's saturation limits) are
 * left out of the decomposition - the applied output minus the feedforward part is not the pre-limit feedback (E10: 100 - 30
 * = 70, not the true 80), so G4 is not re-judged from them; the total output travel stays its own metric next to the
 * feedback part's travel (E09: 40 points and 0); a feedforward input that is invalid while the feedforward is on stays
 * visible as a command-quality issue (FF_INPUT_INVALID_WHILE_ACTIVE), not just "feedforward claims off".
 */
public final class FeedforwardRules {

    private FeedforwardRules() {
    }

    static TypeAssessment evaluate(CplmLoopStructure.Membership m, List<CplmNormalizedSample> own, CplmLoopDynamicsProfile profile) {
        TypeAssessment a = TypeEvaluator.base(m, own);
        a.ownJudgedShare = 1.0;
        int n = own.size(), on = 0, clipped = 0, invalid = 0;
        List<double[]> pairs = new ArrayList<>();                    // {op, ff}
        List<CplmNormalizedSample> withFf = new ArrayList<>();
        double opTravel = 0, fbTravel = 0;
        Double lastOp = null, lastFb = null;
        for (CplmNormalizedSample s : own) {
            Double ff = part(s);
            if (Double.isFinite(s.op)) {
                if (lastOp != null) opTravel += Math.abs(s.op - lastOp);
                lastOp = s.op;
            }
            if (ff == null) {
                if (MemberSignals.present(s, MemberSignals.FF) && !off(s)) invalid++;
                continue;
            }
            if (ff != 0.0 || !off(s)) on++;
            if (Double.isFinite(s.op)) {
                double fb = s.op - ff;
                if (lastFb != null) fbTravel += Math.abs(fb - lastFb);
                lastFb = fb;
            }
            withFf.add(s);
            if (clipped(s.op, profile)) { clipped++; continue; }
            pairs.add(new double[]{s.op, ff});
        }
        a.signalShare = SplitRangeRules.share(withFf.size(), n);
        a.signalState = TypeEvaluator.signalState(a.signalShare);
        a.ffOnShare = SplitRangeRules.share(on, n);
        a.opTravelPp = opTravel;
        if (!withFf.isEmpty()) a.feedbackTravelPp = fbTravel;
        if (clipped > 0) {
            a.clippedShare = SplitRangeRules.share(clipped, n);
            a.flag("FF_OUTPUT_CLIPPED");
        }
        if (invalid > 0) {
            a.ffInvalidShare = SplitRangeRules.share(invalid, n);
            if (a.ffInvalidShare >= 1.0 - RoleDefaults.MASK_FULL_SHARE) a.flag("FF_INPUT_INVALID_WHILE_ACTIVE");
        }
        if (withFf.size() < RoleDefaults.MIN_PAIR_SAMPLES) {
            a.reason = "FEEDFORWARD_SIGNAL_MISSING";
            return a;
        }
        if (pairs.size() < RoleDefaults.MIN_PAIR_SAMPLES) {           // clipped throughout: the feedback part is not known
            a.reason = "OUTPUT_CLIPPED";
            a.ffQuietShare = TypeEvaluator.quietShare(withFf, FeedforwardRules::part, 100.0,
                    TypeDefaults.FF_QUIET_BAND_PCT, TypeDefaults.FF_QUIET_HOLD_S);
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

    /** The output at or beyond the profile's saturation limits (0-100 % after the declared OP range). */
    static boolean clipped(double op, CplmLoopDynamicsProfile profile) {
        if (!Double.isFinite(op)) return false;
        double lo = profile == null ? 5.0 : profile.satLowPct, hi = profile == null ? 95.0 : profile.satHighPct;
        double x = profile == null ? op : profile.normalizeOp(op);
        return x <= lo || x >= hi;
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
