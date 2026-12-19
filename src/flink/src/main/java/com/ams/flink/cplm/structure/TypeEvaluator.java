package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.engine.SignalMath;

import java.util.List;
import java.util.Map;
import java.util.function.Function;

/**
 * CHG-360..CHG-363 (loop types Phase 5): the Long job's entry point for a loop in a confirmed ratio, split range, override
 * or feedforward structure, next to {@link PairEvaluator} (cascade). Called by LongMarkCalculator for each slice; returns
 * null - nothing added to the result - unless the newest own sample's structure has one of the four Phase 5 roles the
 * engine judges (RATIO/RATIO_SLAVE, SPLIT_RANGE/MASTER, OVERRIDE/CANDIDATE, FEEDFORWARD/SLAVE). Wild flow, feedforward
 * input and valve-block loops are judged as standalone loops. Member loops' samples arrive as peer copies (the fan-out
 * routes WILD_FLOW and VALVE_A / VALVE_B loops to the loop judged, {@link #wantedPartners}).
 */
public final class TypeEvaluator {

    private TypeEvaluator() {
    }

    /** The Phase 5 membership the engine judges for this loop, or null (first in this order: ratio, split, override, ff). */
    public static CplmLoopStructure.Membership membership(CplmLoopStructure structure) {
        if (structure == null || structure.memberships == null) return null;
        for (String key : new String[]{"RATIO/RATIO_SLAVE", "SPLIT_RANGE/MASTER", "OVERRIDE/CANDIDATE", "FEEDFORWARD/SLAVE"}) {
            for (CplmLoopStructure.Membership m : structure.memberships) {
                if (m != null && key.equals(RoleApplicability.key(m.kind, m.role))) return m;
            }
        }
        return null;
    }

    /** The member loops whose samples the judged loop needs (wild flow; valve A / B blocks); empty for any other loop. */
    public static java.util.List<String> wantedPartners(CplmLoopStructure structure) {
        java.util.List<String> out = new java.util.ArrayList<>();
        CplmLoopStructure.Membership m = membership(structure);
        if (m == null || m.partners == null) return out;
        for (CplmLoopStructure.Partner p : m.partners) {
            if (p == null || p.loopId == null || p.loopId.isEmpty()) continue;
            boolean want = ("RATIO".equals(m.kind) && "WILD_FLOW".equals(p.role))
                    || ("SPLIT_RANGE".equals(m.kind) && ("VALVE_A".equals(p.role) || "VALVE_B".equals(p.role)));
            if (want && !out.contains(p.loopId)) out.add(p.loopId);
        }
        return out;
    }

    public static TypeAssessment evaluate(String loopId, CplmLoopStructure structure, List<CplmNormalizedSample> own,
                                          Map<String, List<CplmNormalizedSample>> peersById, long start, long end,
                                          CplmLoopDynamicsProfile ownProfile) {
        CplmLoopStructure.Membership m = membership(structure);
        if (m == null || loopId == null) return null;
        List<CplmNormalizedSample> mine = PairTimeline.window(own, start, end);
        switch (m.kind) {
            case "RATIO": return RatioRules.evaluate(loopId, m, mine, peersById, band(loopId, mine, ownProfile));
            case "SPLIT_RANGE": return SplitRangeRules.evaluate(m, mine, peersById, start, end);
            case "OVERRIDE": return OverrideRules.evaluate(m, mine, band(loopId, mine, ownProfile));
            default: return FeedforwardRules.evaluate(m, mine);
        }
    }

    /** The good-error band the short calculation used (the profile passed, else the newest carried one, else the class default). */
    static double band(String loopId, List<CplmNormalizedSample> mine, CplmLoopDynamicsProfile profile) {
        CplmLoopDynamicsProfile p = profile != null ? profile : SignalMath.latestResolvedProfile(mine, mine);
        if (p == null) p = PairEvaluator.classDefault(loopId, mine);
        return p.goodErrorBand();
    }

    static TypeAssessment base(CplmLoopStructure.Membership m, List<CplmNormalizedSample> own) {
        TypeAssessment a = new TypeAssessment();
        a.kind = m.kind;
        a.structureId = m.structureId;
        a.role = m.role;
        a.samples = own.size();
        if (m.partners != null) {
            for (CplmLoopStructure.Partner p : m.partners) if (p != null && p.loopId != null) a.partnerLoopIds.add(p.loopId);
        }
        return a;
    }

    /** The first partner of the given role, or null. */
    static String partner(CplmLoopStructure.Membership m, String role) {
        if (m.partners == null) return null;
        for (CplmLoopStructure.Partner p : m.partners) {
            if (p != null && role.equals(p.role) && p.loopId != null && !p.loopId.isEmpty()) return p.loopId;
        }
        return null;
    }

    static String signalState(double share) {
        if (share >= RoleDefaults.MASK_FULL_SHARE) return "OK";
        return share > 0 ? "PARTIAL" : "MISSING";
    }

    /**
     * The share of samples at which the value stayed within {@code bandPct} % of {@code span} over the previous
     * {@code holdS} seconds (span NaN = the window's own range of the value). Samples without a value are not quiet.
     */
    static double quietShare(List<CplmNormalizedSample> sorted, Function<CplmNormalizedSample, Double> value, double span,
                             double bandPct, double holdS) {
        int n = sorted.size();
        if (n == 0) return 0.0;
        Double[] v = new Double[n];
        double lo = Double.POSITIVE_INFINITY, hi = Double.NEGATIVE_INFINITY;
        for (int i = 0; i < n; i++) {
            v[i] = value.apply(sorted.get(i));
            if (v[i] != null && Double.isFinite(v[i])) { lo = Math.min(lo, v[i]); hi = Math.max(hi, v[i]); }
        }
        double base = Double.isFinite(span) && span > 0 ? span : hi - lo;
        if (!(base > 0)) return 1.0;                               // the value never moved: quiet throughout
        double band = base * bandPct / 100.0;
        long hold = (long) (holdS * 1000);
        int quiet = 0;
        for (int i = 0; i < n; i++) {
            if (v[i] == null) continue;
            double a = v[i], b = v[i];
            boolean ok = true;
            for (int j = i - 1; j >= 0 && sorted.get(i).eventTsMs - sorted.get(j).eventTsMs <= hold; j--) {
                if (v[j] == null) { ok = false; break; }
                a = Math.min(a, v[j]);
                b = Math.max(b, v[j]);
                if (b - a > band) { ok = false; break; }
            }
            if (ok) quiet++;
        }
        return (double) quiet / n;
    }
}
