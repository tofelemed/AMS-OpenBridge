package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Map;

/**
 * CHG-361 (loop types Phase 5, item 5.3): a split-range controller's window. One output drives two valves, so each valve is
 * checked on the samples on its own side of the split: its demand (the output mapped through its split points) against
 * its position. A valve that is shut because the output is on the other side is never "at a limit"; only a valve driven
 * fully open is. The whole-output valve shape check belongs to one valve only when one side held the window.
 *
 * Split points: the structure settings aClosedAt / aOpenAt / bClosedAt / bOpenAt (controller output % where each valve is
 * closed and fully open; open below closed = the valve opens as the output falls). Positions: valve A = the controller's
 * own VP, else the VALVE_A member loop's PV; valve B = the member signal {@code vp_b}, else the VALVE_B member loop's PV.
 */
public final class SplitRangeRules {

    private SplitRangeRules() {
    }

    /** One valve's split points; demand in % open from the controller output %. */
    static final class Geometry {
        final double closedAt, openAt;

        Geometry(double closedAt, double openAt) {
            this.closedAt = closedAt;
            this.openAt = openAt;
        }

        double demand(double op) {
            double d = (op - closedAt) / (openAt - closedAt) * 100.0;
            return Math.max(0.0, Math.min(100.0, d));
        }

        boolean active(double op, double deadBand) {
            return (op - closedAt) * Math.signum(openAt - closedAt) > deadBand;
        }
    }

    /** Valve A's and B's geometry, or null when a split point is missing or a valve's two points are equal. */
    public static Geometry[] geometry(CplmLoopStructure.Membership m) {
        if (m == null || m.aClosedAt == null || m.aOpenAt == null || m.bClosedAt == null || m.bOpenAt == null) return null;
        if (Math.abs(m.aOpenAt - m.aClosedAt) < 1e-9 || Math.abs(m.bOpenAt - m.bClosedAt) < 1e-9) return null;
        return new Geometry[]{new Geometry(m.aClosedAt, m.aOpenAt), new Geometry(m.bClosedAt, m.bOpenAt)};
    }

    public static double deadBand(CplmLoopStructure.Membership m) {
        return m != null && m.splitDeadBand != null ? m.splitDeadBand : TypeDefaults.SPLIT_DEAD_BAND_PP;
    }

    /** "A", "B" or null (at the split, or both valves moving) for one output value; used by System Response too. */
    public static String side(CplmLoopStructure.Membership m, double op) {
        Geometry[] g = geometry(m);
        if (g == null || !Double.isFinite(op)) return null;
        boolean a = g[0].active(op, deadBand(m)), b = g[1].active(op, deadBand(m));
        return a == b ? null : a ? "A" : "B";
    }

    static TypeAssessment evaluate(CplmLoopStructure.Membership m, List<CplmNormalizedSample> own,
                                   Map<String, List<CplmNormalizedSample>> peersById, long start, long end) {
        TypeAssessment a = TypeEvaluator.base(m, own);
        a.ownJudgedShare = 1.0;
        Geometry[] g = geometry(m);
        if (g == null) {
            a.signalState = "NOT_CONFIGURED";
            a.reason = "SPLIT_POINTS_MISSING";
            return a;
        }
        double db = deadBand(m);
        String loopA = TypeEvaluator.partner(m, "VALVE_A"), loopB = TypeEvaluator.partner(m, "VALVE_B");
        List<CplmNormalizedSample> pa = peers(peersById, loopA), pb = peers(peersById, loopB);
        int n = own.size(), onlyA = 0, onlyB = 0, atSplit = 0, crossings = 0, both = 0;
        String last = null;
        Double[] posA = new Double[n], posB = new Double[n];
        String srcA = "NONE", srcB = "NONE";
        for (int i = 0; i < n; i++) {
            CplmNormalizedSample s = own.get(i);
            boolean ia = g[0].active(s.op, db), ib = g[1].active(s.op, db);
            if (ia && !ib) onlyA++;
            else if (ib && !ia) onlyB++;
            else if (!ia) atSplit++;
            String side = ia == ib ? null : ia ? "A" : "B";
            if (side != null) {
                if (last != null && !last.equals(side)) crossings++;
                last = side;
            }
            posA[i] = MemberSignals.vp(s);
            if (posA[i] != null) srcA = "OWN_VP";
            else if ((posA[i] = MemberSignals.partnerPv(pa, s.eventTsMs)) != null && "NONE".equals(srcA)) srcA = "MEMBER_LOOP";
            posB[i] = MemberSignals.value(s, MemberSignals.VP_B);
            if (posB[i] != null) srcB = "VP_B";
            else if ((posB[i] = MemberSignals.partnerPv(pb, s.eventTsMs)) != null && "NONE".equals(srcB)) srcB = "MEMBER_LOOP";
            if (posA[i] != null && posB[i] != null) both++;
        }
        double hours = Math.max(end - start, 1L) / 3_600_000.0;
        a.sideAShare = share(onlyA, n);
        a.sideBShare = share(onlyB, n);
        a.atSplitShare = share(atSplit, n);
        a.crossingsPerHour = crossings / hours;
        a.dominantSide = a.sideAShare >= RoleDefaults.MASK_FULL_SHARE ? "A" : a.sideBShare >= RoleDefaults.MASK_FULL_SHARE ? "B" : null;
        a.signalShare = share(both, n);
        a.signalState = TypeEvaluator.signalState(a.signalShare);
        a.valves = new ArrayList<>();
        a.valves.add(valve("A", srcA, loopA, g[0], g[1], own, posA, db));
        a.valves.add(valve("B", srcB, loopB, g[1], g[0], own, posB, db));
        if (a.crossingsPerHour >= TypeDefaults.SPLIT_CROSSINGS_PER_HOUR_FLAG) a.flag("SPLIT_POINT_CYCLING");
        TypeAssessment.Valve worst = null;
        for (TypeAssessment.Valve v : a.valves) {
            if (!"STUCK".equals(v.state) && !"VP_NOT_FOLLOWING".equals(v.state)) continue;
            a.flag("VALVE_" + v.valve + "_" + v.state);
            if (worst == null || rank(v) > rank(worst)) worst = v;
        }
        if (worst != null) {
            a.finding = "FINAL_ELEMENT_NONLINEARITY";
            a.findingValve = worst.valve;
            a.reason = "VALVE_" + worst.valve + "_" + worst.state;
        }
        return a;
    }

    static TypeAssessment.Valve valve(String name, String src, String memberLoop, Geometry me, Geometry other,
                                      List<CplmNormalizedSample> own, Double[] pos, double db) {
        TypeAssessment.Valve v = new TypeAssessment.Valve();
        v.valve = name;
        v.positionSource = src;
        v.memberLoopId = "MEMBER_LOOP".equals(src) ? memberLoop : null;
        int n = own.size(), active = 0, withPos = 0, mismatch = 0, saturated = 0, closedByOther = 0;
        double dLo = Double.POSITIVE_INFINITY, dHi = Double.NEGATIVE_INFINITY, pLo = dLo, pHi = dHi, travel = 0;
        Double prev = null;
        for (int i = 0; i < n; i++) {
            double op = own.get(i).op;
            boolean on = me.active(op, db);
            if (!on && other.active(op, db)) closedByOther++;
            if (pos[i] != null) {
                if (prev != null) travel += Math.abs(pos[i] - prev);
                prev = pos[i];
            }
            if (!on) continue;
            active++;
            double d = me.demand(op);
            if (d >= 100.0 - RoleDefaults.LIMIT_TOLERANCE_PP) saturated++;
            if (pos[i] == null) continue;
            withPos++;
            dLo = Math.min(dLo, d);
            dHi = Math.max(dHi, d);
            pLo = Math.min(pLo, pos[i]);
            pHi = Math.max(pHi, pos[i]);
            if (Math.abs(pos[i] - d) > RoleDefaults.VP_MISMATCH_PP) mismatch++;
        }
        v.activeShare = share(active, n);
        v.saturatedShare = share(saturated, n);
        v.closedByOtherSideShare = share(closedByOther, n);
        v.travelPp = "NONE".equals(src) ? null : travel;
        if (withPos > 0) v.mismatchShare = (double) mismatch / withPos;
        if ("NONE".equals(src)) v.state = "NO_VP";
        else if (withPos < RoleDefaults.MIN_PAIR_SAMPLES) v.state = "NOT_RESOLVABLE";
        else if (dHi - dLo >= TypeDefaults.VALVE_STUCK_DEMAND_MOVE_PP && pHi - pLo < TypeDefaults.VALVE_STUCK_BAND_PP) v.state = "STUCK";
        else if (v.mismatchShare >= RoleDefaults.VP_MISMATCH_MIN_SHARE) v.state = "VP_NOT_FOLLOWING";
        else v.state = "VP_FOLLOWS";
        return v;
    }

    private static int rank(TypeAssessment.Valve v) {
        return ("STUCK".equals(v.state) ? 2 : 1) * 1000 + (int) Math.round((v.mismatchShare == null ? 0 : v.mismatchShare) * 999);
    }

    private static List<CplmNormalizedSample> peers(Map<String, List<CplmNormalizedSample>> byId, String loop) {
        return loop == null || byId == null ? Collections.emptyList() : MemberSignals.sorted(byId.get(loop));
    }

    static double share(int k, int n) {
        return n == 0 ? 0.0 : (double) k / n;
    }
}
