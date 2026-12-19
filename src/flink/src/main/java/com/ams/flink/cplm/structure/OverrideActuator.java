package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.List;
import java.util.Map;

/**
 * R02 section 11 (CHG-405, item H7, E11, T22): the override's shared actuator, judged once and whatever controller is
 * selected. The owner is the first candidate by loop id (the same on every candidate's window); only its window judges the
 * actuator, so one valve fault is one issue. The applied selected command per sample: the controller whose {@code sel} flag
 * says it is selected (own, else a candidate partner fanned out to the owner), else the declared selector rule (LOW = the
 * smallest, HIGH = the largest candidate output) when every candidate's output is known; otherwise unknown - never inferred
 * from equal outputs (D08). The residual is the usable VP (quality / hold age) minus that command; a position that lags
 * its command by up to {@code vp_lag_tolerance_s} is not a mismatch. The residual alone is not stiction proof: it is named
 * as "does not follow the selected command" ({@link TypeAttribution}), and a failed positioner turns it into a feedback
 * fault at fusion.
 */
final class OverrideActuator {

    private OverrideActuator() {
    }

    /** The first candidate by loop id: own and every CANDIDATE partner. */
    static String owner(String loopId, CplmLoopStructure.Membership m) {
        String owner = loopId;
        for (String c : candidates(m)) if (owner == null || c.compareTo(owner) < 0) owner = c;
        return owner;
    }

    static List<String> candidates(CplmLoopStructure.Membership m) {
        List<String> out = new ArrayList<>();
        if (m.partners == null) return out;
        for (CplmLoopStructure.Partner p : m.partners) {
            if (p != null && "CANDIDATE".equals(p.role) && p.loopId != null && !p.loopId.isEmpty() && !out.contains(p.loopId)) out.add(p.loopId);
        }
        return out;
    }

    static void judge(TypeAssessment a, String loopId, CplmLoopStructure.Membership m, List<CplmNormalizedSample> own,
                      Map<String, List<CplmNormalizedSample>> peersById, CplmLoopDynamicsProfile profile) {
        a.actuatorOwnerLoopId = owner(loopId, m);
        if (loopId == null || !loopId.equals(a.actuatorOwnerLoopId)) return;    // judged on the owner's window only
        List<List<CplmNormalizedSample>> others = new ArrayList<>();
        for (String c : candidates(m)) {
            if (c.equals(loopId)) continue;
            others.add(MemberSignals.sorted(peersById == null ? null : peersById.get(c)));
        }
        double maxAgeS = profile == null ? CplmLoopDynamicsProfile.VP_MAX_AGE_S_DEFAULT : profile.vpMaxAgeS;
        int n = own.size(), withVp = 0, invalid = 0, mismatch = 0, flagged = 0, rule = 0;
        long[] ts = new long[n];
        double[] cmd = new double[n];
        double residual = 0;
        for (int i = 0; i < n; i++) {
            CplmNormalizedSample s = own.get(i);
            ts[i] = s.eventTsMs;
            cmd[i] = Double.NaN;
            Double f = MemberSignals.value(s, MemberSignals.SEL);
            if (f != null && f >= TypeDefaults.SELECTED_THRESHOLD && Double.isFinite(s.op)) { cmd[i] = s.op; flagged++; continue; }
            boolean allKnown = Double.isFinite(s.op);
            double lo = s.op, hi = s.op;
            for (List<CplmNormalizedSample> o : others) {
                CplmNormalizedSample p = MemberSignals.at(o, s.eventTsMs);
                if (p == null || !p.isGoodQuality() || !Double.isFinite(p.op)) { allKnown = false; continue; }
                Double pf = MemberSignals.value(p, MemberSignals.SEL);
                if (pf != null && pf >= TypeDefaults.SELECTED_THRESHOLD) { cmd[i] = p.op; break; }
                lo = Math.min(lo, p.op);
                hi = Math.max(hi, p.op);
            }
            if (Double.isFinite(cmd[i])) { flagged++; continue; }
            if (allKnown && !others.isEmpty() && ("LOW".equals(m.selector) || "HIGH".equals(m.selector))) {
                cmd[i] = "LOW".equals(m.selector) ? lo : hi;
                rule++;
            }
        }
        long lag = BranchMap.lagMs();
        for (int i = 0; i < n; i++) {
            if (!Double.isFinite(cmd[i])) continue;
            CplmNormalizedSample s = own.get(i);
            Double vp = MemberSignals.vp(s, maxAgeS);
            if (vp == null) {
                if (MemberSignals.vpPresent(s)) invalid++;
                continue;
            }
            withVp++;
            residual += vp - cmd[i];
            if (BranchMap.outsideWithLag(ts, cmd, i, vp, RoleDefaults.VP_MISMATCH_PP, lag)) mismatch++;
        }
        a.appliedCommandSource = flagged == 0 && rule == 0 ? "UNKNOWN" : rule == 0 ? "SELECTED_FLAG"
                : flagged == 0 ? "SELECTOR_RULE" : "SELECTED_FLAG_AND_SELECTOR_RULE";
        if (withVp > 0) {
            a.actuatorResidualMeanPp = residual / withVp;
            a.actuatorMismatchShare = (double) mismatch / withVp;
        }
        if (withVp == 0 && invalid == 0) a.actuatorState = flagged + rule == 0 ? "COMMAND_UNKNOWN" : "NO_VP";
        else if (withVp < RoleDefaults.MIN_PAIR_SAMPLES && invalid >= RoleDefaults.MIN_PAIR_SAMPLES) {
            a.actuatorState = "FEEDBACK_FAULT";
            a.flag("OVERRIDE_ACTUATOR_FEEDBACK_FAULT");
        } else if (withVp < RoleDefaults.MIN_PAIR_SAMPLES) a.actuatorState = "NOT_RESOLVABLE";
        else if (a.actuatorMismatchShare >= RoleDefaults.VP_MISMATCH_MIN_SHARE) {
            a.actuatorState = "VP_NOT_FOLLOWING";
            a.flag("OVERRIDE_ACTUATOR_NOT_FOLLOWING");
            a.finding = "FINAL_ELEMENT_NONLINEARITY";
            a.findingValve = TypeAttribution.SHARED_VALVE;
        } else a.actuatorState = "VP_FOLLOWS";
    }
}
