package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.fusion.BlockingExclusions;
import com.ams.flink.cplm.fusion.FusionEvidence;

/**
 * CHG-360..CHG-364 (loop types Phase 5): the fusion stage's rules for a ratio slave, a split-range controller, an override
 * candidate and a feedforward controlled loop. The same four hooks as {@link RoleVerdict}, each a no-op when the long
 * record carries no {@code structure} (every loop outside these structures - the parity rule) or when the structure's
 * member signals did not arrive this window (then only the {@code structure} object itself is added, its signal_state saying
 * MISSING or NOT_CONFIGURED).
 */
public final class TypeVerdict {
    static final String NA = RoleVerdict.NA;

    private TypeVerdict() {
    }

    /** True when the structure's rules may change this window (member signals present). */
    static boolean active(TypeAssessment t) {
        return t != null && !"MISSING".equals(t.signalState) && !"NOT_CONFIGURED".equals(t.signalState);
    }

    public static boolean excluded(CplmGateResult r) {
        TypeAssessment t = r.structure;
        return active(t) && t.ownExclusion != null;
    }

    /** Hook 2: an override candidate that was not selected for most of the window is not judged (never a fault). */
    public static CplmGateResult exclude(CplmGateResult r) {
        TypeAssessment t = r.structure;
        String other = t.reason != null && t.reason.startsWith("SELECTED:") ? t.reason.substring(9) : "the other controller";
        BlockingExclusions.block(r, "EXCLUDED_" + t.ownExclusion, "Override: " + other + " was selected for most of the window");
        r.recommendation = "No action on this loop: the selector chose " + other + ". This controller is judged while it is selected.";
        return r;
    }

    /** Hook 3: families the role's masks do not let be selected this window. */
    public static void restrict(FusionEvidence ev, CplmGateResult r, CplmLoopDynamicsProfile profile) {
        TypeAssessment t = r.structure;
        if (!active(t)) return;
        String valve = blocked(t, RoleApplicability.Check.VALVE_SHAPE), effort = blocked(t, RoleApplicability.Check.EFFORT),
                osc = blocked(t, RoleApplicability.Check.OSCILLATION);
        if ("FEEDFORWARD".equals(t.kind) && "PASS".equals(feedbackEffort(r, t))) effort = "FEEDFORWARD_PART";
        if (valve != null) {
            ev.stictionQualified = false;
            ev.geometrySelectable = false;
            r.familyDisqualifiers.add("stiction:" + valve);
            r.familyDisqualifiers.add("geometry:" + valve);
        }
        if (effort != null) {
            ev.effortQualified = false;
            r.familyDisqualifiers.add("effort:" + effort);
        }
        if (osc != null) {
            ev.oscillationQualified = false;
            ev.oscillationEvidence = false;
            r.familyDisqualifiers.add("oscillation:" + osc);
        }
    }

    /** Hook 4: notes, NOT_APPLICABLE gates and the re-judged gates; on every path of the verdict. */
    public static CplmGateResult finish(CplmGateResult r, CplmLoopDynamicsProfile profile) {
        TypeAssessment t = r.structure;
        if (t == null) return r;
        if (!active(t)) return r;                                       // signal_state on the structure object says why
        for (String f : t.flags) RoleVerdict.flag(r, f);
        if (t.ownExclusion != null) return r;
        RoleApplicability.Check[] checks = RoleApplicability.Check.values();
        for (RoleApplicability.Check c : checks) {
            if (blocked(t, c) == null) continue;
            switch (c) {
                case SP_BEHAVIOUR: r.gate2Status = NA; break;
                case CONTROL_ERROR: r.gate3Status = NA; break;
                case EFFORT: r.gate4Status = NA; break;
                case OSCILLATION: r.gate5Status = NA; r.gate6Status = NA; break;
                case REGION_LIMITS: r.gate10Status = NA; break;
                case VALVE_SHAPE: r.gate7Status = NA; r.gate8Status = NA; r.gate9Status = NA; break;
                default: break;
            }
        }
        if ("FEEDFORWARD".equals(t.kind)) {
            String g4 = feedbackEffort(r, t);
            if (g4 != null && !NA.equals(r.gate4Status)) r.gate4Status = g4;
        }
        if (maskedErrorApplies(t) && blocked(t, RoleApplicability.Check.CONTROL_ERROR) == null) maskedError(r, t, profile);
        if ("SPLIT_RANGE".equals(t.kind) && t.dominantSide != null) RoleVerdict.flag(r, "VALVE_SHAPE_ON_VALVE_" + t.dominantSide);
        return r;
    }

    /** Ratio below-low-wild-flow samples and override not-selected samples are taken out of G3 (per sample). */
    static boolean maskedErrorApplies(TypeAssessment t) {
        if ("RATIO".equals(t.kind)) return t.lowWildFlowShare != null && t.lowWildFlowShare > 0;
        return "OVERRIDE".equals(t.kind) && t.ownMaskedSamples != null;
    }

    static void maskedError(CplmGateResult r, TypeAssessment t, CplmLoopDynamicsProfile profile) {
        String g3 = r.gate3Status;
        if (!"PASS".equals(g3) && !"WARN".equals(g3)) return;
        if (t.ownMaskedSamples == null || t.ownMaskedSamples < RoleDefaults.MIN_PAIR_SAMPLES || t.ownMaskedGoodErrorPct == null
                || profile == null) {
            r.gate3Status = NA;
            return;
        }
        r.gate3Status = t.ownMaskedGoodErrorPct >= profile.goodErrorPctPassMin ? "PASS" : "WARN";
    }

    /** G4 on the feedback part only (output minus the feedforward part); null when the feedforward part is too small to matter. */
    static String feedbackEffort(CplmGateResult r, TypeAssessment t) {
        if (t.ffExplainedShare == null || t.feedbackEffortFactor == null || t.ffExplainedShare < TypeDefaults.FF_EXPLAINED_MIN_SHARE) {
            return null;
        }
        if (!(r.gate4HighRatio > 0) || !(r.gate4WarnRatio > 0)) return null;
        double activity = (r.activityRatioNorm != null ? r.activityRatioNorm : r.effortRatio) * t.feedbackEffortFactor;
        return activity > r.gate4HighRatio ? "STRONG" : activity > r.gate4WarnRatio ? "WARN" : "PASS";
    }

    /** Why the check does not count this window (a disqualifier reason), or null when it counts. */
    static String blocked(TypeAssessment t, RoleApplicability.Check c) {
        switch (RoleApplicability.rule(t.kind, t.role, c)) {
            case OFF: return "NOT_APPLICABLE_FOR_ROLE";
            case WHILE_SP_QUIET: return share(t.spQuietShare) >= RoleDefaults.MASK_FULL_SHARE ? null : "ROLE_MASK_SP_NOT_QUIET";
            case WHILE_FF_QUIET: return share(t.ffQuietShare) >= RoleDefaults.MASK_FULL_SHARE ? null : "ROLE_MASK_FF_MOVING";
            case WHILE_SELECTED:
                if (c == RoleApplicability.Check.MODE || c == RoleApplicability.Check.CONTROL_ERROR) return null;   // exclusion / per sample
                return 1.0 - share(t.notSelectedShare) >= RoleDefaults.MASK_FULL_SHARE ? null : "ROLE_MASK_NOT_SELECTED";
            case PER_VALVE:
                return c == RoleApplicability.Check.VALVE_SHAPE && t.dominantSide == null ? "SPLIT_RANGE_BOTH_SIDES" : null;
            default: return null;
        }
    }

    private static double share(Double v) {
        return v == null ? 0.0 : v;
    }
}
