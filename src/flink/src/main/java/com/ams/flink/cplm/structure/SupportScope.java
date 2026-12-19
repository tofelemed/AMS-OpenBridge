package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopStructure;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * CHG-415 (SME review R02 13 and 18, item L5, #42 deferred): the configurations this release does not calculate. R02 18: "the
 * product must know which claims are supported and abstain from unsupported ones". A loop declares them in the registry
 * ({@link CplmLoopStructure#measurementKind}, {@link CplmLoopStructure#operationClass}) or on its CASCADE structure
 * ({@link CplmLoopStructure.Membership#cascadeLevels} above 2):
 *
 * <pre>
 * reason                                         checks NOT_SUPPORTED (they read the declared PV / need the missing context)
 * MEASUREMENT_KIND_NOT_SUPPORTED:VOTED_2OO3      G3 G4 G5 G6 G7 G8 G9 G11 G12 G13 G15 - every check that reads the PV; the
 * MEASUREMENT_KIND_NOT_SUPPORTED:MEDIAN_SELECTED    mode (G1), set point (G2), region (G2r), output limits (G10) and valve
 * MEASUREMENT_KIND_NOT_SUPPORTED:COMPENSATED        position (G14) checks do not read it and stay evaluated
 * LOOP_CLASS_NOT_SUPPORTED:MULTI_STAGE_CASCADE   G1 G3 G12 G13 G15 - mode authority, tracking, response and pair attribution
 *                                                need every active path and intermediate authority
 * LOOP_CLASS_NOT_SUPPORTED:BATCH_RECIPE          G1 G2 G2r G3 G12 G13 G15 - recipe phases, ramps and soaks are intended moves
 * </pre>
 *
 * A NOT_SUPPORTED check is published as NOT_EVALUATED with {@code eligibility.<gate> = {status: NOT_SUPPORTED, reason}}; its
 * metrics are absent (null), never a value or a 0. G15 not supported = no verdict: the diagnosis becomes
 * {@code EXCLUDED_NOT_SUPPORTED} (every count, KPI and episode treats an EXCLUDED_ window as "not judged": no episode opens, an
 * open one stays open) unless the window was already not judged (EXCLUDED_* / INSUFFICIENT_DATA keep their own reason).
 * A loop without a declaration is untouched (the result is byte-identical).
 */
public final class SupportScope {
    public static final String MEASUREMENT_KIND = "MEASUREMENT_KIND_NOT_SUPPORTED:";
    public static final String LOOP_CLASS = "LOOP_CLASS_NOT_SUPPORTED:";
    public static final String MULTI_STAGE_CASCADE = "MULTI_STAGE_CASCADE";
    public static final String DIAGNOSIS = "EXCLUDED_NOT_SUPPORTED";

    static final String[] PV_GATES = {"G3", "G4", "G5", "G6", "G7", "G8", "G9", "G11", "G12", "G13", "G15"};
    static final String[] MULTI_STAGE_GATES = {"G1", "G3", "G12", "G13", "G15"};
    static final String[] BATCH_GATES = {"G1", "G2", "G2r", "G3", "G12", "G13", "G15"};

    private SupportScope() {
    }

    /** The not-supported reasons a loop's structure declares, in a fixed order; null when none (the usual case). */
    public static String[] reasons(CplmLoopStructure s) {
        if (s == null) return null;
        List<String> out = new ArrayList<>(2);
        if (s.measurementKind != null) out.add(MEASUREMENT_KIND + s.measurementKind);
        if (multiStage(s)) out.add(LOOP_CLASS + MULTI_STAGE_CASCADE);
        if (s.operationClass != null) out.add(LOOP_CLASS + s.operationClass);
        return out.isEmpty() ? null : out.toArray(new String[0]);
    }

    /**
     * CHG-399: the reasons for a bounded path's window (on-demand evaluation, historical replay, evidence reconstruction): the
     * structure stamped on the window's newest sample when there is one, else - only when the run had no structure context at
     * all - the registry's current envelope (as the live profile join stamps it; a standalone declared loop gets no segment).
     */
    public static String[] reasons(CplmLoopStructure stamped, boolean hadContext, String loopId,
                                   com.ams.flink.cplm.CplmDynamicsParameterSetSupport.Lookup lookup) {
        if (stamped != null || hadContext) return reasons(stamped);
        return reasons(com.ams.flink.cplm.CplmLoopStructureParser.of(loopId, lookup));
    }

    /** The censor prefix of a System Response event on a loop whose G12 is not supported (CHG-399). */
    public static final String RESPONSE_CENSOR = "LOOP_NOT_SUPPORTED:";

    /**
     * CHG-399 (R02 18): the reason the loop's G12 (System Response) is NOT_SUPPORTED - the first declared reason that covers
     * G12 - or null (every loop without a declaration; checked without allocating, it runs on every Response sample). The
     * Response job then captures nothing on the loop: no event, no model, no tuning advice.
     */
    public static String g12Reason(CplmLoopStructure s) {
        if (s == null || (s.measurementKind == null && s.operationClass == null && !multiStage(s))) return null;
        Map<String, String> g = gates(reasons(s));
        return g == null ? null : g.get("G12");
    }

    static boolean multiStage(CplmLoopStructure s) {
        if (s.memberships == null) return false;
        for (CplmLoopStructure.Membership m : s.memberships) {
            if (m != null && "CASCADE".equals(m.kind) && m.cascadeLevels != null && m.cascadeLevels > 2) return true;
        }
        return false;
    }

    /** The gates each reason makes NOT_SUPPORTED: gate -> the first reason that covers it, in gate order of the reasons. */
    public static Map<String, String> gates(String[] reasons) {
        if (reasons == null || reasons.length == 0) return null;
        Map<String, String> out = new LinkedHashMap<>();
        for (String r : reasons) {
            if (r == null) continue;
            for (String g : gatesOf(r)) out.putIfAbsent(g, r);
        }
        return out.isEmpty() ? null : out;
    }

    static String[] gatesOf(String reason) {
        if (reason.startsWith(MEASUREMENT_KIND)) return PV_GATES;
        if (reason.equals(LOOP_CLASS + MULTI_STAGE_CASCADE)) return MULTI_STAGE_GATES;
        if (reason.startsWith(LOOP_CLASS)) return BATCH_GATES;
        return new String[0];
    }

    /** Marks the fused result (no-op without reasons). Idempotent. */
    public static CplmGateResult apply(CplmGateResult r, String[] reasons) {
        Map<String, String> gates = gates(reasons);
        if (r == null || gates == null) return r;
        r.notSupported = gates;
        for (String g : gates.keySet()) setStatus(r, g);
        if (!gates.containsKey("G15")) return r;
        String d = r.diagnosis == null ? "" : r.diagnosis;
        if (d.startsWith("EXCLUDED_") || "INSUFFICIENT_DATA".equals(d)) {
            r.gate15Status = "NOT_EVALUATED";
            return r;
        }
        r.diagnosis = DIAGNOSIS;
        r.gate15Status = "NOT_EVALUATED";
        r.verdictV2 = new com.ams.flink.cplm.fusion.FusionVerdictV2();     // no hypotheses, no leading cause
        r.selectedFamily = "NONE";
        r.familyScore = 0;
        r.confidence = 0;
        r.severity = "LOW";
        r.insufficientEvidenceReason = String.join(",", reasons);
        r.statusReason = r.insufficientEvidenceReason;
        r.recommendation = "Not supported yet for this loop (" + words(reasons) + "): no performance verdict is made. "
                + "The mode and valve checks that do not depend on it are still shown.";
        return r;
    }

    private static String words(String[] reasons) {
        StringBuilder b = new StringBuilder();
        for (String r : reasons) {
            String w = r.substring(r.indexOf(':') + 1).replace('_', ' ').toLowerCase(java.util.Locale.ROOT);
            if (r.startsWith(MEASUREMENT_KIND)) w = w + " measurement";
            b.append(b.length() == 0 ? "" : ", ").append(w);
        }
        return b.toString();
    }

    private static void setStatus(CplmGateResult r, String gate) {
        String n = "NOT_EVALUATED";
        switch (gate) {
            case "G1": r.gate1Status = n; break;
            case "G2": r.gate2Status = n; break;
            case "G2r": r.gate2rStatus = n; break;
            case "G3": r.gate3Status = n; break;
            case "G4": r.gate4Status = n; break;
            case "G5": r.gate5Status = n; break;
            case "G6": r.gate6Status = n; break;
            case "G7": r.gate7Status = n; break;
            case "G8": r.gate8Status = n; break;
            case "G9": r.gate9Status = n; break;
            case "G10": r.gate10Status = n; break;
            case "G11": r.gate11Status = n; break;
            case "G12": r.gate12Status = n; break;
            case "G13": r.gate13Status = n; break;
            case "G14": r.gate14Status = n; break;
            case "G15": r.gate15Status = n; break;
            default: break;
        }
    }

    /** Whether {@code gate}'s metrics must be absent on {@code r} (a NOT_SUPPORTED check). */
    public static boolean absent(CplmGateResult r, String gate) {
        return r != null && r.notSupported != null && r.notSupported.containsKey(gate);
    }
}
