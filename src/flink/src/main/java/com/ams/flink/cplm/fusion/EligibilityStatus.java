package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.engine.MethodEligibility;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.LinkedHashMap;
import java.util.Map;

/**
 * CHG-423 (SME review R02 17 / 17.1, item M9): each gate's status in the R02 eligibility vocabulary, next to the existing gate
 * statuses (which stay as they are):
 * <pre>
 * EVALUATED               the gate ran (PASS / WARN / FAIL / STRONG / EXCLUDED / a band / INSUFFICIENT_EVIDENCE)
 * NOT_APPLICABLE          the check does not apply to this loop, role or mode (NOT_APPLICABLE; a mode exclusion)
 * INVALID_INPUT           a required input was invalid (bad / unknown quality, an instrument or sensor exclusion)
 * INSUFFICIENT_DATA       not enough valid data or cadence (incomplete window, long metrics not qualified, bandwidth)
 * UNKNOWN_CONTEXT         the structure or authority context it needs is missing or unknown
 * INSUFFICIENT_EXCITATION no movement to observe (no step / reference excitation)
 * NOT_SUPPORTED           CHG-415 (R02 13 / 18): the loop's declared measurement kind or class is not calculated in this
 *                         release; reason MEASUREMENT_KIND_NOT_SUPPORTED:&lt;kind&gt; / LOOP_CLASS_NOT_SUPPORTED:&lt;class&gt;
 * </pre>
 * Published compactly as {@code eligibility: {gate: {status, reason}}} for every gate that is NOT EVALUATED; a gate absent
 * from the object was EVALUATED (an evaluated gate carries no reason). A metric of a gate that was not evaluated is absent
 * (null) in the result, never 0 (CplmGateResult).
 */
public final class EligibilityStatus {
    public static final String EVALUATED = "EVALUATED";
    public static final String NOT_APPLICABLE = "NOT_APPLICABLE";
    public static final String INVALID_INPUT = "INVALID_INPUT";
    public static final String INSUFFICIENT_DATA = "INSUFFICIENT_DATA";
    public static final String UNKNOWN_CONTEXT = "UNKNOWN_CONTEXT";
    public static final String INSUFFICIENT_EXCITATION = "INSUFFICIENT_EXCITATION";
    public static final String NOT_SUPPORTED = "NOT_SUPPORTED";

    static final String[] GATES = {"G0", "G1", "G2", "G2r", "G3", "G4", "G5", "G6", "G7", "G8", "G9", "G10", "G11", "G12", "G13",
            "G14", "G15"};

    private EligibilityStatus() {
    }

    /** Whether a public gate status means "not evaluated" (PENDING / blank / NOT_EVALUATED). */
    public static boolean notEvaluated(String status) {
        return status == null || status.isEmpty() || "PENDING".equals(status) || "NOT_EVALUATED".equals(status);
    }

    /** {gate: [status, reason]} for every gate of {@code r} that was not EVALUATED, in gate order. */
    public static Map<String, String[]> of(CplmGateResult r) {
        Map<String, String[]> out = new LinkedHashMap<>();
        String[] statuses = {r.gate0Status, r.gate1Status, r.gate2Status, r.gate2rStatus, r.gate3Status, r.gate4Status, r.gate5Status,
                r.gate6Status, r.gate7Status, r.gate8Status, r.gate9Status, r.gate10Status, r.gate11Status, r.gate12Status,
                r.gate13Status, r.gate14Status, r.gate15Status};
        String[] context = context(r);
        for (int i = 0; i < GATES.length; i++) {
            String[] e = classify(GATES[i], statuses[i], r, context);
            if (e != null) out.put(GATES[i], e);
        }
        return out;
    }

    /** One gate: null when EVALUATED. */
    static String[] classify(String gate, String status, CplmGateResult r, String[] context) {
        String unsupported = r.notSupported == null ? null : r.notSupported.get(gate);      // CHG-415: declared, wins
        if (unsupported != null) return new String[]{NOT_SUPPORTED, unsupported};
        if ("NOT_APPLICABLE".equals(status)) return new String[]{NOT_APPLICABLE, "NOT_APPLICABLE"};
        if (!notEvaluated(status)) return null;
        if ("G0".equals(gate)) return new String[]{INSUFFICIENT_DATA, "NO_DATA"};
        if (context != null) return context;
        MethodEligibility.Verdict m = r.methodEligibility == null ? null : r.methodEligibility.get(gate);
        if (m != null && "LIMITED".equals(m.state)) return new String[]{INSUFFICIENT_DATA, m.reason};
        if ("G12".equals(gate) && r.observabilityFlags != null && r.observabilityFlags.contains("NO_STEP_TEST"))
            return new String[]{INSUFFICIENT_EXCITATION, "NO_STEP_TEST"};
        if ("G14".equals(gate) && !r.vpAvailable) return new String[]{INSUFFICIENT_DATA, "NO_VP"};
        if (!r.longMetricsQualified) return new String[]{INSUFFICIENT_DATA, "LONG_METRICS_NOT_QUALIFIED"};
        return new String[]{INSUFFICIENT_DATA, "NOT_EVALUATED"};
    }

    /** The window-level reason every not-evaluated gate shares, or null (then each gate's own reason applies). */
    static String[] context(CplmGateResult r) {
        if ("FAIL".equals(r.gate0Status)) {
            String g0 = r.gate0Reason == null ? "" : r.gate0Reason;
            return g0.contains("QUALITY") ? new String[]{INVALID_INPUT, g0} : new String[]{INSUFFICIENT_DATA, g0.isEmpty() ? "G0_FAIL" : g0};
        }
        String d = r.diagnosis == null ? "" : r.diagnosis;
        // CHG-415: "not supported" is per gate (above); the other not-evaluated gates keep their own reasons
        if (com.ams.flink.cplm.structure.SupportScope.DIAGNOSIS.equals(d)) return null;
        if ("EXCLUDED_INSTRUMENT_HEALTH".equals(d) || "EXCLUDED_SENSOR".equals(d) || "EXCLUDED_DATA_QUALITY".equals(d))
            return new String[]{INVALID_INPUT, d.substring("EXCLUDED_".length())};
        // a mode, region or role exclusion (manual, outside the region, waiting for the slave, counted on the partner, not
        // selected, ...): the checks do not apply to this loop in this window - unless the loop type's member signals are
        // missing, then the context that decided it is unknown. Missing member signals alone leave each gate's own reason.
        if (d.startsWith("EXCLUDED_")) {
            if (r.structure != null && ("MISSING".equals(r.structure.signalState) || "NOT_CONFIGURED".equals(r.structure.signalState)))
                return new String[]{UNKNOWN_CONTEXT, "STRUCTURE_" + r.structure.signalState};
            return new String[]{NOT_APPLICABLE, d.substring("EXCLUDED_".length())};
        }
        if ("INSUFFICIENT_DATA".equals(d)) return new String[]{INSUFFICIENT_DATA, "INSUFFICIENT_DATA"};
        return null;
    }

    public static void write(ObjectNode out, CplmGateResult r) {
        for (Map.Entry<String, String[]> e : of(r).entrySet()) {
            ObjectNode o = out.putObject(e.getKey());
            o.put("status", e.getValue()[0]);
            o.put("reason", e.getValue()[1]);
        }
    }
}
