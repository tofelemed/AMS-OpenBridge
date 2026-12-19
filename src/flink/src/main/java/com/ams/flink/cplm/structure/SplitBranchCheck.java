package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.List;

/**
 * R02 section 10 / 12.1 (CHG-400 / CHG-404, items H2 + M10): one split-range valve's figures against its own applied command
 * ({@link BranchMap.Branch#demand}): active / saturated / closed-by-another-valve shares, demanded travel (from its own
 * command) and measured travel (from its usable position), and its state. Split out of {@link SplitRangeRules}.
 *
 * <ul>
 *   <li>UNAVAILABLE: declared bypassed - no position judgement (its demand and travel are still shown);</li>
 *   <li>NO_BRANCH_CONFIRMED: no position source, while the controller carries a VP that is not confirmed to any valve (D06);</li>
 *   <li>NO_VP: no position source;</li>
 *   <li>FEEDBACK_FAULT: the position was present but unusable (BAD or held too long) on most of its active samples - a
 *       position-feedback fault of its own, never stiction and never "no valve finding" silently;</li>
 *   <li>NOT_RESOLVABLE: too few usable samples on its active side;</li>
 *   <li>STUCK: its own demand moved {@code valve_stuck_demand_move_pp} while the position stayed within {@code valve_stuck_band_pp};</li>
 *   <li>VP_NOT_FOLLOWING: the position further than {@code vp_mismatch_pp} from every own command of the last
 *       {@code vp_lag_tolerance_s} (positioner lag, L3) on {@code vp_mismatch_min_share} of its samples; else VP_FOLLOWS.</li>
 * </ul>
 */
final class SplitBranchCheck {

    private SplitBranchCheck() {
    }

    static TypeAssessment.Valve valve(BranchMap.Branch b, BranchMap map, SplitRangeRules.Position p, List<CplmNormalizedSample> own,
                                      long[] ts, boolean ownVpUnassigned) {
        TypeAssessment.Valve v = new TypeAssessment.Valve();
        v.valve = b.name;
        v.positionSource = p.source;
        v.memberLoopId = "MEMBER_LOOP".equals(p.source) ? p.memberLoop : null;
        v.available = b.available;
        int n = own.size(), active = 0, withPos = 0, invalid = 0, mismatch = 0, saturated = 0, closedByOther = 0;
        double dLo = Double.POSITIVE_INFINITY, dHi = Double.NEGATIVE_INFINITY, pLo = dLo, pHi = dHi, travel = 0, demanded = 0;
        double[] cmd = new double[n];
        Double prev = null;
        for (int i = 0; i < n; i++) {
            double op = own.get(i).op;
            cmd[i] = Double.isFinite(op) ? b.demand(op) : Double.NaN;
            if (i > 0 && Double.isFinite(cmd[i]) && Double.isFinite(cmd[i - 1])) demanded += Math.abs(cmd[i] - cmd[i - 1]);
            if (p.pos[i] != null) {
                if (prev != null) travel += Math.abs(p.pos[i] - prev);
                prev = p.pos[i];
            }
        }
        long lag = BranchMap.lagMs();
        for (int i = 0; i < n; i++) {
            double op = own.get(i).op;
            if (!Double.isFinite(op)) continue;
            boolean on = b.active(op, map.deadBand);
            if (!on && otherActive(map, b, op)) closedByOther++;
            if (!on) continue;
            active++;
            if (cmd[i] >= 100.0 - RoleDefaults.LIMIT_TOLERANCE_PP) saturated++;
            if (p.invalid[i]) invalid++;
            if (p.pos[i] == null) continue;
            withPos++;
            dLo = Math.min(dLo, cmd[i]);
            dHi = Math.max(dHi, cmd[i]);
            pLo = Math.min(pLo, p.pos[i]);
            pHi = Math.max(pHi, p.pos[i]);
            if (BranchMap.outsideWithLag(ts, cmd, i, p.pos[i], RoleDefaults.VP_MISMATCH_PP, lag)) mismatch++;
        }
        v.activeShare = SplitRangeRules.share(active, n);
        v.saturatedShare = SplitRangeRules.share(saturated, n);
        v.closedByOtherSideShare = SplitRangeRules.share(closedByOther, n);
        v.demandedTravelPp = demanded;
        v.travelPp = "NONE".equals(p.source) ? null : travel;
        if (withPos > 0) v.mismatchShare = (double) mismatch / withPos;
        if (invalid > 0) v.feedbackInvalidShare = (double) invalid / (invalid + withPos);
        if (!b.available) v.state = "UNAVAILABLE";
        else if ("NONE".equals(p.source) && invalid == 0) v.state = ownVpUnassigned ? "NO_BRANCH_CONFIRMED" : "NO_VP";
        else if (withPos < RoleDefaults.MIN_PAIR_SAMPLES && invalid >= RoleDefaults.MIN_PAIR_SAMPLES) {
            v.state = "FEEDBACK_FAULT";
            v.feedbackFault = "POSITION_INVALID";
        } else if (withPos < RoleDefaults.MIN_PAIR_SAMPLES) v.state = "NOT_RESOLVABLE";
        else if (dHi - dLo >= TypeDefaults.VALVE_STUCK_DEMAND_MOVE_PP && pHi - pLo < TypeDefaults.VALVE_STUCK_BAND_PP) v.state = "STUCK";
        else if (v.mismatchShare >= RoleDefaults.VP_MISMATCH_MIN_SHARE) v.state = "VP_NOT_FOLLOWING";
        else v.state = "VP_FOLLOWS";
        return v;
    }

    private static boolean otherActive(BranchMap map, BranchMap.Branch me, double op) {
        for (BranchMap.Branch o : map.branches) if (o != me && o.active(op, map.deadBand)) return true;
        return false;
    }
}
