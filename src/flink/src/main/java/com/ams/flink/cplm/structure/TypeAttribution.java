package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;

/**
 * CHG-364 (loop types Phase 5): after the persistence step (FusionStep, next to {@link PairAttribution}) a split-range
 * controller whose per-valve check found a valve that does not follow its demand (or is stuck) gets that finding with the
 * valve named: a clear window (NO_CALL / INSUFFICIENT_EVIDENCE) becomes DETECTED_FINAL_ELEMENT_NONLINEARITY at the lowest
 * band; a banded finding keeps its diagnosis and names the valve in the recommendation; an excluded window is left as it is.
 * A no-op for every other loop.
 */
public final class TypeAttribution {

    private TypeAttribution() {
    }

    public static CplmGateResult apply(CplmGateResult r) {
        TypeAssessment t = r == null ? null : r.structure;
        if (t == null || t.finding == null || t.findingValve == null || !TypeVerdict.active(t)) return r;
        String d = r.diagnosis == null ? "" : r.diagnosis;
        if (d.startsWith("EXCLUDED_")) return r;
        String words = "valve " + t.findingValve + ("STUCK".equals(stateOf(t)) ? " is stuck" : " does not follow its demand");
        RoleVerdict.flag(r, "SPLIT_VALVE_FINDING");
        if ("NO_CALL".equals(d) || "INSUFFICIENT_EVIDENCE".equals(d)) {
            r.diagnosis = "DETECTED_" + t.finding;
            r.gate15Status = "DETECTED";
            r.severity = "LOW";
            r.confidence = Math.max(r.confidence, 0.35);
            r.recommendation = "Split range: " + words + ". Check that valve and its positioner.";
            return r;
        }
        r.recommendation = (r.recommendation == null || r.recommendation.isEmpty() ? "" : r.recommendation + " ")
                + "Split range: " + words + ".";
        return r;
    }

    private static String stateOf(TypeAssessment t) {
        if (t.valves == null) return null;
        for (TypeAssessment.Valve v : t.valves) if (t.findingValve.equals(v.valve)) return v.state;
        return null;
    }
}
