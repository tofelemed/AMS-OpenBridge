package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.fusion.BlockingExclusions;
import com.ams.flink.cplm.fusion.FusionEvidence;
import com.ams.flink.cplm.structure.RoleApplicability.Check;
import com.ams.flink.cplm.structure.RoleApplicability.Rule;

/**
 * CHG-265 / CHG-266 / CHG-267 (loop types Phase 2, items 2.2-2.4): the fusion stage's role rules for a cascade member.
 * Four hooks in CplmGateFusionEngine, each a no-op when the long record carries no {@code cascade} (every loop outside a
 * cascade - the parity rule):
 *
 * <ol>
 *   <li>{@link #carry}: the pair rides the verdict</li>
 *   <li>{@link #exclude}: a loop its cascade state does not let be judged (a master waiting for its slave, a bypassed
 *       slave, a block not controlling) is EXCLUDED_&lt;reason&gt; instead of "not in automatic" - after the data-quality
 *       exclusions, before G1</li>
 *   <li>{@link #restrict}: families the role switches OFF, or whose periods (while closed, while the SP is quiet, while
 *       the slave controls - closed or SP quiet, CHG-274) do not cover the window, cannot be selected</li>
 *   <li>{@link #finish}: the role's checks are published as NOT_APPLICABLE (never passed or failed); a master's control
 *       error is re-judged on the closed periods only; the declared normal mode is flagged when it was not kept</li>
 * </ol>
 */
public final class RoleVerdict {

    private RoleVerdict() {
    }

    /** Hook 1: the pair rides the verdict; null for a loop in no cascade. */
    public static PairAssessment carry(CplmGateResult result, CplmLongDiagnosticsResult longD) {
        PairAssessment p = longD == null ? null : longD.cascade;
        result.cascade = p;
        result.structure = longD == null ? null : longD.structure;            // CHG-360: Phase 5 structures ride too
        return p;
    }

    public static boolean excluded(PairAssessment p) {
        return p != null && p.ownExclusion != null;
    }

    /** Hook 2: the cascade state's exclusion, in plain words. */
    public static CplmGateResult exclude(CplmGateResult result, PairAssessment p) {
        String partner = p.partnerLoopId == null ? "the partner loop" : p.partnerLoopId;
        String reason, action;
        switch (p.ownExclusion) {
            case "WAITING_FOR_SLAVE":
                reason = "Cascade open: waiting for the slave " + partner + " to return to cascade";
                action = "No action on this loop. Return " + partner + " to cascade; its own result says why it left.";
                break;
            case "BYPASSED":
                reason = "Primary direct: the master " + partner + " drives the valve; this loop is bypassed";
                action = "No action on this loop while it is in primary direct.";
                break;
            default:
                reason = "Not controlling (initialisation, tracking or out of service) for most of the window";
                action = "Check why the loop is not controlling before judging its performance.";
        }
        BlockingExclusions.block(result, "EXCLUDED_" + p.ownExclusion, reason);
        result.recommendation = action;
        return result;
    }

    /** Hook 3: the role's families that may not be selected this window. */
    public static void restrict(FusionEvidence ev, CplmGateResult result, PairAssessment p) {
        if (p == null || judgedAsStandalone(p)) return;
        String valve = blocked(p, Check.VALVE_SHAPE);
        if (valve != null) {
            ev.stictionQualified = false;
            ev.geometrySelectable = false;
            result.familyDisqualifiers.add("stiction:" + valve);
            result.familyDisqualifiers.add("geometry:" + valve);
        }
        String effort = blocked(p, Check.EFFORT);
        if (effort != null) {
            ev.effortQualified = false;
            result.familyDisqualifiers.add("effort:" + effort);
        }
        String osc = blocked(p, Check.OSCILLATION);
        if (osc != null) {
            ev.oscillationQualified = false;
            ev.oscillationEvidence = false;
            result.familyDisqualifiers.add("oscillation:" + osc);
        }
    }

    /** Hook 4: on every path of the verdict (excluded or not). */
    public static CplmGateResult finish(CplmGateResult result, CplmLoopDynamicsProfile profile) {
        // CHG-265: a note, never a block. CHG-420 (R02 15.2 / D10): judged only against a declared required duty, on the
        // closed-when-required share of the required-and-known time; no duty = no compliance note
        NormalModeDetail duty = result.normalModeDetail;
        if (result.normalMode != null && duty != null && duty.requiredPct != null && profile != null
                && duty.requiredPct < profile.g1AutoFractionPass) {
            flag(result, "NOT_IN_NORMAL_MODE");
        }
        PairAssessment p = result.cascade;
        if (p == null) return result;
        // CHG-420: "should be closed" is a duty verdict - only with a declared duty, on the closed share of the KNOWN time
        if (duty != null && duty.requiredDuty != null && p.unknownShare < 1.0
                && p.closedShare / (1.0 - p.unknownShare) < RoleDefaults.CLOSED_TARGET_SHARE) flag(result, "CASCADE_NOT_CLOSED");
        // R02 L2 (CHG-398): UNEXPLAINED_DEMAND_MISMATCH; a record before R02 says CHECK_LINK_OR_SCALING
        if ("UNEXPLAINED_DEMAND_MISMATCH".equals(p.linkState) || "CHECK_LINK_OR_SCALING".equals(p.linkState)) {
            flag(result, "CASCADE_CHECK_LINK");
        }
        if (judgedAsStandalone(p)) return result;
        if (blocked(p, Check.SP_BEHAVIOUR) != null) result.gate2Status = NA;
        if (blocked(p, Check.EFFORT) != null) result.gate4Status = NA;
        if (blocked(p, Check.OSCILLATION) != null) {
            result.gate5Status = NA;
            result.gate6Status = NA;
        }
        if (blocked(p, Check.VALVE_SHAPE) != null) {
            result.gate7Status = NA;
            result.gate8Status = NA;
            result.gate9Status = NA;
            if (rule(p, Check.VALVE_SHAPE) == Rule.OFF) result.gate14Status = NA;   // no valve at all (a master)
        }
        if (rule(p, Check.CONTROL_ERROR) == Rule.WHILE_CLOSED) controlErrorWhileClosed(result, p, profile);
        return result;
    }

    static final String NA = "NOT_APPLICABLE";

    /** Item 2.4: a master's G3 on its closed periods only (unchanged when the window was closed throughout). */
    static void controlErrorWhileClosed(CplmGateResult result, PairAssessment p, CplmLoopDynamicsProfile profile) {
        String g3 = result.gate3Status;
        if (!"PASS".equals(g3) && !"WARN".equals(g3)) return;                // not evaluated: nothing to re-judge
        if (p.closedShare >= 1.0) return;
        if (p.ownMaskedSamples < RoleDefaults.MIN_PAIR_SAMPLES || p.closedShare < RoleDefaults.ROLE_JUDGED_MIN_SHARE
                || !Double.isFinite(p.ownMaskedGoodErrorPct) || profile == null) {
            result.gate3Status = NA;
            return;
        }
        result.gate3Status = p.ownMaskedGoodErrorPct >= profile.goodErrorPctPassMin ? "PASS" : "WARN";
    }

    /** A master whose slave was in PRD for the window drives the valve itself: judged as a standalone loop. */
    static boolean judgedAsStandalone(PairAssessment p) {
        return p.isMaster() && p.primaryDirectShare >= RoleDefaults.MASK_FULL_SHARE;
    }

    static Rule rule(PairAssessment p, Check c) {
        return RoleApplicability.rule("CASCADE", p.role, c);
    }

    /** Why the check does not count this window (a disqualifier reason), or null when it counts. */
    static String blocked(PairAssessment p, Check c) {
        switch (rule(p, c)) {
            case OFF: return "NOT_APPLICABLE_FOR_ROLE";
            case WHILE_CLOSED: return p.closedShare >= RoleDefaults.MASK_FULL_SHARE ? null : "ROLE_MASK_CASCADE_NOT_CLOSED";
            case WHILE_SP_QUIET: return p.spQuietShare >= RoleDefaults.MASK_FULL_SHARE ? null : "ROLE_MASK_SP_NOT_QUIET";
            case WHILE_CLOSED_OR_SP_QUIET:                            // CHG-274; a pre-CHG-274 record reads as before
                if (valveMaskShare(p) >= RoleDefaults.MASK_FULL_SHARE) return null;
                return Double.isFinite(p.slaveValveMaskShare) ? "ROLE_MASK_NOT_CLOSED_OR_SP_QUIET" : "ROLE_MASK_SP_NOT_QUIET";
            default: return null;
        }
    }

    /**
     * CHG-274: the share a slave's valve shape is judged on - closed or SP quiet; a long record written before CHG-274 has
     * no such share and keeps the old rule (SP quiet).
     */
    public static double valveMaskShare(PairAssessment p) {
        return Double.isFinite(p.slaveValveMaskShare) ? p.slaveValveMaskShare : p.spQuietShare;
    }

    static void flag(CplmGateResult r, String f) {
        if (!r.observabilityFlags.contains(f)) r.observabilityFlags.add(f);
    }
}
