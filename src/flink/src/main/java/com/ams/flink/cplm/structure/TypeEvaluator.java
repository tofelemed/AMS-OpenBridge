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

    /** The judged Phase 5 roles in the order the primary is picked (ratio, split, override, feedforward). */
    private static final String[] ORDER = {"RATIO/RATIO_SLAVE", "SPLIT_RANGE/MASTER", "OVERRIDE/CANDIDATE", "FEEDFORWARD/SLAVE"};

    /** The Phase 5 membership the engine judges first for this loop, or null (first in this order: ratio, split, override, ff). */
    public static CplmLoopStructure.Membership membership(CplmLoopStructure structure) {
        List<CplmLoopStructure.Membership> all = memberships(structure);
        return all.isEmpty() ? null : all.get(0);
    }

    /**
     * R02 section 3 (CHG-408, item M8): EVERY judged Phase 5 membership of the loop, the primary first (the order above), each
     * kind once - a loop can be a ratio slave, a feedforward's controlled loop and an override candidate at the same time.
     */
    public static List<CplmLoopStructure.Membership> memberships(CplmLoopStructure structure) {
        List<CplmLoopStructure.Membership> out = new java.util.ArrayList<>();
        if (structure == null || structure.memberships == null) return out;
        for (String key : ORDER) {
            for (CplmLoopStructure.Membership m : structure.memberships) {
                if (m != null && key.equals(RoleApplicability.key(m.kind, m.role))) { out.add(m); break; }
            }
        }
        return out;
    }

    /**
     * The member loops whose samples the judged loop needs: the wild flow, the valve A / B loops and - on the override's
     * actuator owner only (R02 H7) - the other candidates; empty for any other loop.
     */
    public static java.util.List<String> wantedPartners(CplmLoopStructure structure) {
        return wantedPartners(null, structure);
    }

    /** As {@link #wantedPartners(CplmLoopStructure)} for the loop {@code self} (needed for the override's actuator owner). */
    public static java.util.List<String> wantedPartners(String self, CplmLoopStructure structure) {
        java.util.List<String> out = new java.util.ArrayList<>();
        for (CplmLoopStructure.Membership m : memberships(structure)) {
            if (m.partners == null) continue;
            for (CplmLoopStructure.Partner p : m.partners) {
                if (p == null || p.loopId == null || p.loopId.isEmpty()) continue;
                boolean want = ("RATIO".equals(m.kind) && "WILD_FLOW".equals(p.role))
                        || ("SPLIT_RANGE".equals(m.kind) && ("VALVE_A".equals(p.role) || "VALVE_B".equals(p.role)))
                        || ("OVERRIDE".equals(m.kind) && "CANDIDATE".equals(p.role) && self != null
                            && self.equals(OverrideActuator.owner(self, m)));
                if (want && !out.contains(p.loopId)) out.add(p.loopId);
            }
        }
        return out;
    }

    /**
     * The loop's judged structures: the primary assessment (null when the loop has no judged Phase 5 role), every further
     * membership on its {@link TypeAssessment#others} (R02 M8). A structure whose member signals or settings did not arrive is
     * marked INSUFFICIENT_STRUCTURE_CONTEXT; its loop's local measurements are left as they are.
     */
    public static TypeAssessment evaluate(String loopId, CplmLoopStructure structure, List<CplmNormalizedSample> own,
                                          Map<String, List<CplmNormalizedSample>> peersById, long start, long end,
                                          CplmLoopDynamicsProfile ownProfile) {
        List<CplmLoopStructure.Membership> all = memberships(structure);
        if (all.isEmpty() || loopId == null) return null;
        List<CplmNormalizedSample> mine = PairTimeline.window(own, start, end);
        CplmLoopDynamicsProfile profile = profile(loopId, mine, ownProfile);
        TypeAssessment primary = null;
        for (CplmLoopStructure.Membership m : all) {
            TypeAssessment t = one(loopId, m, mine, peersById, start, end, profile);
            if (!TypeVerdict.active(t)) t.contextStatus = "INSUFFICIENT_STRUCTURE_CONTEXT";
            if (primary == null) primary = t;
            else {
                if (primary.others == null) primary.others = new java.util.ArrayList<>();
                primary.others.add(t);
            }
        }
        return primary;
    }

    private static TypeAssessment one(String loopId, CplmLoopStructure.Membership m, List<CplmNormalizedSample> mine,
                                      Map<String, List<CplmNormalizedSample>> peersById, long start, long end,
                                      CplmLoopDynamicsProfile profile) {
        switch (m.kind) {
            case "RATIO": return RatioRules.evaluate(loopId, m, mine, peersById, profile.goodErrorBand());
            case "SPLIT_RANGE": return SplitRangeRules.evaluate(m, mine, peersById, start, end, profile);
            case "OVERRIDE": return OverrideRules.evaluate(loopId, m, mine, peersById, start, end, profile.goodErrorBand(), profile);
            default: return FeedforwardRules.evaluate(m, mine, profile);
        }
    }

    /** The profile the short calculation used (the profile passed, else the newest carried one, else the class default). */
    static CplmLoopDynamicsProfile profile(String loopId, List<CplmNormalizedSample> mine, CplmLoopDynamicsProfile profile) {
        CplmLoopDynamicsProfile p = profile != null ? profile : SignalMath.latestResolvedProfile(mine, mine);
        return p != null ? p : PairEvaluator.classDefault(loopId, mine);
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
