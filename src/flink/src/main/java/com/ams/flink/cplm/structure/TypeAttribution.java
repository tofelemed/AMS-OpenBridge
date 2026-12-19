package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;

/**
 * CHG-364 (loop types Phase 5): after the persistence step (FusionStep, next to {@link PairAttribution}) a split-range
 * controller whose per-valve check found a valve that does not follow its demand (or is stuck) gets that finding with the
 * valve named: a clear window (NO_CALL / INSUFFICIENT_EVIDENCE) becomes DETECTED_FINAL_ELEMENT_NONLINEARITY at the lowest
 * band; a banded finding keeps its diagnosis and names the valve in the recommendation; an excluded window is left as it is.
 * A no-op for every other loop.
 *
 * R02 (CHG-400 / CHG-405 / CHG-408):
 * <ul>
 *   <li>{@link #applyHealth} (before fusion, H2): a valve whose positioner the health lanes know as failed is a position
 *       FEEDBACK_FAULT, not STUCK / VP_NOT_FOLLOWING - never stiction; the same for the override's shared actuator. The
 *       lanes give a loop's positioner (the worst of its own when it has several), so with two valves on one controller a
 *       failed positioner withholds the stuck / not-following claim of either - never confirms one;</li>
 *   <li>a position-feedback fault is reported as its own issue (flag and recommendation), never silently dropped;</li>
 *   <li>the override's shared actuator (judged once, on its owner) keeps its finding even on a window where the owner was not
 *       selected (EXCLUDED_NOT_SELECTED): the valve is judged whatever controller is selected (H7, T22);</li>
 *   <li>every structure of the loop counts (M8): the first one with a finding names it.</li>
 * </ul>
 */
public final class TypeAttribution {
    /** The override's shared actuator, as named in a finding. */
    public static final String SHARED_VALVE = "SHARED";

    private TypeAttribution() {
    }

    /**
     * H2: the positioner health of each judged valve (the loop's own position, a valve loop's position, the override's
     * actuator) from the instrument lanes; the caller passes them only when they are a window reading (health enforced).
     * UNKNOWN changes nothing.
     */
    public static void applyHealth(TypeAssessment structure, PairHealthInput health, String loopId, long start, long end) {
        if (health == null) return;
        for (TypeAssessment t : TypeVerdict.all(structure)) {
            if (t.valves != null) {
                boolean changed = false;
                for (TypeAssessment.Valve v : t.valves) {
                    String loop = "MEMBER_LOOP".equals(v.positionSource) ? v.memberLoopId : loopId;
                    PairHealthInput.Validity p = health.positioner(loop, start, end);
                    v.positionerHealth = p.name();
                    if (p == PairHealthInput.Validity.INVALID && ("STUCK".equals(v.state) || "VP_NOT_FOLLOWING".equals(v.state))) {
                        t.flags.remove("VALVE_" + v.valve + "_" + v.state);
                        v.state = "FEEDBACK_FAULT";
                        v.feedbackFault = "POSITIONER_FAILED";
                        changed = true;
                    }
                }
                if (changed) SplitRangeRules.name(t);
            }
            if ("OVERRIDE".equals(t.kind) && "VP_NOT_FOLLOWING".equals(t.actuatorState) && loopId != null
                    && loopId.equals(t.actuatorOwnerLoopId) && health.positioner(loopId, start, end) == PairHealthInput.Validity.INVALID) {
                t.actuatorState = "FEEDBACK_FAULT";
                t.flags.remove("OVERRIDE_ACTUATOR_NOT_FOLLOWING");
                t.flag("OVERRIDE_ACTUATOR_FEEDBACK_FAULT");
                t.finding = null;
                t.findingValve = null;
            }
        }
    }

    public static CplmGateResult apply(CplmGateResult r) {
        if (r == null || r.structure == null) return r;
        String feedback = feedbackFaults(r.structure);
        TypeAssessment t = null;
        for (TypeAssessment x : TypeVerdict.all(r.structure)) {
            if (x.finding != null && x.findingValve != null && TypeVerdict.active(x)) { t = x; break; }
        }
        String d = r.diagnosis == null ? "" : r.diagnosis;
        boolean override = t != null && SHARED_VALVE.equals(t.findingValve);
        boolean actuatorOnExcluded = override && "EXCLUDED_NOT_SELECTED".equals(d);
        if (t == null || (d.startsWith("EXCLUDED_") && !actuatorOnExcluded)) {
            if (feedback != null) note(r, feedback);
            return r;
        }
        String words = override
                ? "the shared valve does not follow the selected command"
                : "valve " + t.findingValve + ("STUCK".equals(stateOf(t)) ? " is stuck" : " does not follow its demand");
        String prefix = override ? "Override: " : "Split range: ";
        RoleVerdict.flag(r, override ? "OVERRIDE_ACTUATOR_FINDING" : "SPLIT_VALVE_FINDING");
        if ("NO_CALL".equals(d) || "INSUFFICIENT_EVIDENCE".equals(d) || actuatorOnExcluded) {
            r.diagnosis = "DETECTED_" + t.finding;
            r.gate15Status = "DETECTED";
            r.severity = "LOW";
            r.confidence = Math.max(r.confidence, 0.35);
            r.recommendation = prefix + words + (override ? ", whichever controller is selected" : "")
                    + ". Check that valve and its positioner.";
        } else {
            r.recommendation = (r.recommendation == null || r.recommendation.isEmpty() ? "" : r.recommendation + " ")
                    + prefix + words + ".";
        }
        if (feedback != null) note(r, feedback);
        return r;
    }

    /** The valves whose position feedback is not valid (split range and override actuator), as words; null when none. */
    static String feedbackFaults(TypeAssessment structure) {
        StringBuilder b = new StringBuilder();
        for (TypeAssessment t : TypeVerdict.all(structure)) {
            if (t.valves != null) {
                for (TypeAssessment.Valve v : t.valves) {
                    if ("FEEDBACK_FAULT".equals(v.state)) b.append(b.length() == 0 ? "" : ", ").append("valve ").append(v.valve);
                }
            }
            if ("FEEDBACK_FAULT".equals(t.actuatorState)) b.append(b.length() == 0 ? "" : ", ").append("the shared valve");
        }
        return b.length() == 0 ? null : b.toString();
    }

    /** R02 12.1 (E12, T24): a position-feedback fault is its own issue - named, never stiction, never silently dropped. */
    private static void note(CplmGateResult r, String valves) {
        RoleVerdict.flag(r, "POSITION_FEEDBACK_FAULT");
        String text = "The position feedback of " + valves + " is not valid, so its position checks are off: check the "
                + "positioner and travel sensor. This is not a sticking valve.";
        r.recommendation = r.recommendation == null || r.recommendation.isEmpty() ? text : r.recommendation + " " + text;
    }

    private static String stateOf(TypeAssessment t) {
        if (t.valves == null) return null;
        for (TypeAssessment.Valve v : t.valves) if (t.findingValve.equals(v.valve)) return v.state;
        return null;
    }
}
