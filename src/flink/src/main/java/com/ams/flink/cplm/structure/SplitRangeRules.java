package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * CHG-361 (loop types Phase 5, item 5.3) with R02 section 10 (CHG-401 / CHG-404, items H3 + M10): a split-range controller's
 * window. One output drives two or more valves through the {@link BranchMap}: each valve is checked against its OWN applied
 * command (the output mapped through its closed / open points), never the parent output. A valve shut because the output
 * is on another valve's side is never "at a limit"; a designed endpoint (one valve fully open while the next takes over) is
 * no overall limitation either - only a bypassed valve that is demanded while the available ones can give no more is
 * (capacity limited at the transition, T19). Output in OVERLAP (two valves open) is its own regime: each valve still
 * follows its own command there, but the whole-output shape belongs to no single valve.
 *
 * Positions (R02 12.1 / D06): the controller's own VP only for the valve {@code vpBranch} names (not confirmed = used for no
 * valve) and only when usable (quality and hold age, {@link MemberSignals#vp}); valve B also from the member signal
 * {@code vp_b}; valves A / B from the VALVE_A / VALVE_B member loops. A position present but unusable on most of a valve's
 * samples is FEEDBACK_FAULT - a fault of its own, never stiction; a failed positioner turns STUCK / VP_NOT_FOLLOWING into
 * the same at fusion ({@link TypeAttribution#applyHealth}).
 */
public final class SplitRangeRules {

    private SplitRangeRules() {
    }

    /** Valve A's or B's split points; demand in % open from the controller output % (System Response, two valves). */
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

    /** The two valves' geometry (System Response's one model per side); null unless the map has exactly two valves. */
    public static Geometry[] geometry(CplmLoopStructure.Membership m) {
        BranchMap map = BranchMap.of(m);
        if (map == null || map.branches.size() != 2) return null;
        BranchMap.Branch a = map.branches.get(0), b = map.branches.get(1);
        return new Geometry[]{new Geometry(a.closedAt, a.openAt), new Geometry(b.closedAt, b.openAt)};
    }

    public static double deadBand(CplmLoopStructure.Membership m) {
        return m != null && m.splitDeadBand != null ? m.splitDeadBand : TypeDefaults.SPLIT_DEAD_BAND_PP;
    }

    /** "A", "B" or null (at the split, in overlap, or not two valves) for one output value; used by System Response too. */
    public static String side(CplmLoopStructure.Membership m, double op) {
        BranchMap map = BranchMap.of(m);
        if (map == null || map.branches.size() != 2) return null;
        String r = map.regime(op);
        if (r == null || BranchMap.GAP.equals(r) || BranchMap.OVERLAP.equals(r)) return null;
        return r.equals(map.branches.get(0).name) ? "A" : "B";
    }

    /** R02 (CHG-404): the valve name, OVERLAP or GAP for one output value; null without a usable map. */
    public static String regime(CplmLoopStructure.Membership m, double op) {
        BranchMap map = BranchMap.of(m);
        return map == null ? null : map.regime(op);
    }

    static TypeAssessment evaluate(CplmLoopStructure.Membership m, List<CplmNormalizedSample> own,
                                   Map<String, List<CplmNormalizedSample>> peersById, long start, long end,
                                   CplmLoopDynamicsProfile profile) {
        TypeAssessment a = TypeEvaluator.base(m, own);
        a.ownJudgedShare = 1.0;
        BranchMap map = BranchMap.of(m);
        if (map == null) {
            a.signalState = "NOT_CONFIGURED";
            a.reason = "SPLIT_POINTS_MISSING";
            return a;
        }
        a.vpBranch = map.vpBranch;
        double maxAgeS = profile == null ? CplmLoopDynamicsProfile.VP_MAX_AGE_S_DEFAULT : profile.vpMaxAgeS;
        int n = own.size(), gap = 0, overlap = 0, crossings = 0, capacity = 0;
        long[] ts = new long[n];
        Map<String, Integer> single = new HashMap<>();
        String last = null;
        double parentTravel = 0;
        boolean ownVpUnassigned = false;
        for (int i = 0; i < n; i++) {
            CplmNormalizedSample s = own.get(i);
            ts[i] = s.eventTsMs;
            if (i > 0 && Double.isFinite(s.op) && Double.isFinite(own.get(i - 1).op)) parentTravel += Math.abs(s.op - own.get(i - 1).op);
            if (map.vpBranch == null && MemberSignals.vpPresent(s)) ownVpUnassigned = true;
            String r = map.regime(s.op);
            if (r == null) continue;
            if (BranchMap.GAP.equals(r)) gap++;
            else if (BranchMap.OVERLAP.equals(r)) overlap++;
            else {
                single.merge(r, 1, Integer::sum);
                if (last != null && !last.equals(r)) crossings++;
                last = r;
            }
            if (capacityLimited(map, s.op)) capacity++;
        }
        double hours = Math.max(end - start, 1L) / 3_600_000.0;
        a.sideAShare = share(single.getOrDefault("A", 0), n);
        a.sideBShare = share(single.getOrDefault("B", 0), n);
        a.atSplitShare = share(gap, n);
        a.overlapShare = share(overlap, n);
        a.crossingsPerHour = crossings / hours;
        a.parentTravelPp = parentTravel;
        a.capacityLimitedShare = share(capacity, n);
        for (Map.Entry<String, Integer> e : single.entrySet()) {
            if (share(e.getValue(), n) >= RoleDefaults.MASK_FULL_SHARE) a.dominantSide = e.getKey();
        }
        List<Position> positions = new ArrayList<>();
        for (BranchMap.Branch b : map.branches) positions.add(Position.read(m, map, b, own, peersById, maxAgeS));
        int withAll = 0;
        for (int i = 0; i < n; i++) {
            boolean all = true;
            for (Position p : positions) if (p.pos[i] == null) all = false;
            if (all) withAll++;
        }
        a.valves = new ArrayList<>();
        for (int k = 0; k < map.branches.size(); k++) {
            a.valves.add(SplitBranchCheck.valve(map.branches.get(k), map, positions.get(k), own, ts, ownVpUnassigned));
        }
        a.signalShare = share(withAll, n);
        a.signalState = TypeEvaluator.signalState(a.signalShare);
        if (a.crossingsPerHour >= TypeDefaults.SPLIT_CROSSINGS_PER_HOUR_FLAG) a.flag("SPLIT_POINT_CYCLING");
        if (ownVpUnassigned) a.flag("SPLIT_VP_BRANCH_NOT_CONFIRMED");
        if (capacity > 0) a.flag("SPLIT_CAPACITY_LIMITED");
        name(a);
        return a;
    }

    /** The flags per valve and the worst valve finding (stuck before not following); re-run after a health change. */
    static void name(TypeAssessment a) {
        a.finding = null;
        a.findingValve = null;
        TypeAssessment.Valve worst = null;
        for (TypeAssessment.Valve v : a.valves) {
            if ("FEEDBACK_FAULT".equals(v.state)) a.flag("VALVE_" + v.valve + "_FEEDBACK_FAULT");
            if (!"STUCK".equals(v.state) && !"VP_NOT_FOLLOWING".equals(v.state)) continue;
            a.flag("VALVE_" + v.valve + "_" + v.state);
            if (worst == null || rank(v) > rank(worst)) worst = v;
        }
        if (worst != null) {
            a.finding = "FINAL_ELEMENT_NONLINEARITY";
            a.findingValve = worst.valve;
            a.reason = "VALVE_" + worst.valve + "_" + worst.state;
        }
    }

    /**
     * T19: a bypassed valve is commanded open while every available valve that is commanded is already fully open - the
     * arrangement has no more capacity here. A designed endpoint with the next valve available is never counted (T16).
     */
    static boolean capacityLimited(BranchMap map, double op) {
        if (!Double.isFinite(op)) return false;
        boolean bypassedDemanded = false;
        for (BranchMap.Branch b : map.branches) {
            if (!b.active(op, map.deadBand)) continue;
            if (!b.available) bypassedDemanded = true;
            else if (b.demand(op) < 100.0 - RoleDefaults.LIMIT_TOLERANCE_PP) return false;
        }
        return bypassedDemanded;
    }

    /** One valve's position per sample: the usable value (or null) and whether a value was present but unusable. */
    static final class Position {
        String source = "NONE", memberLoop;
        Double[] pos;
        boolean[] invalid;

        static Position read(CplmLoopStructure.Membership m, BranchMap map, BranchMap.Branch b, List<CplmNormalizedSample> own,
                             Map<String, List<CplmNormalizedSample>> peersById, double maxAgeS) {
            Position p = new Position();
            int n = own.size();
            p.pos = new Double[n];
            p.invalid = new boolean[n];
            boolean ownVp = b.name.equals(map.vpBranch), vpB = "B".equals(b.name);
            String loop = "A".equals(b.name) ? TypeEvaluator.partner(m, "VALVE_A") : vpB ? TypeEvaluator.partner(m, "VALVE_B") : null;
            List<CplmNormalizedSample> member = loop == null || peersById == null
                    ? Collections.emptyList() : MemberSignals.sorted(peersById.get(loop));
            for (int i = 0; i < n; i++) {
                CplmNormalizedSample s = own.get(i);
                if (ownVp && MemberSignals.vpPresent(s)) {
                    p.pos[i] = MemberSignals.vp(s, maxAgeS);
                    if (p.pos[i] != null) p.source = "OWN_VP";
                } else if (vpB && MemberSignals.present(s, MemberSignals.VP_B)) {
                    p.pos[i] = MemberSignals.value(s, MemberSignals.VP_B);
                    if (p.pos[i] != null && !"OWN_VP".equals(p.source)) p.source = "VP_B";
                } else {
                    if (MemberSignals.at(member, s.eventTsMs) == null) continue;
                    p.pos[i] = MemberSignals.partnerPv(member, s.eventTsMs);
                    if (p.pos[i] != null && "NONE".equals(p.source)) {
                        p.source = "MEMBER_LOOP";
                        p.memberLoop = loop;
                    }
                }
                p.invalid[i] = p.pos[i] == null;
            }
            return p;
        }
    }

    private static int rank(TypeAssessment.Valve v) {
        return ("STUCK".equals(v.state) ? 2 : 1) * 1000 + (int) Math.round((v.mismatchShare == null ? 0 : v.mismatchShare) * 999);
    }

    static double share(int k, int n) {
        return n == 0 ? 0.0 : (double) k / n;
    }
}
