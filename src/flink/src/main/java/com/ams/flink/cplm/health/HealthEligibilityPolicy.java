package com.ams.flink.cplm.health;

import java.io.Serializable;

/**
 * v2.5 Task 1H.4 (spec v6 §4.6): the gate impact policy as a table, never as arithmetic on
 * flags. The result is the measurement ELIGIBILITY of one signal over one device interval
 * (identification / shape / reliability), plus the descriptive eligibility where the spec
 * separates the two (a function check excludes identification but only limits description).
 */
public final class HealthEligibilityPolicy {
    public static final class Result implements Serializable {
        private static final long serialVersionUID = 1L;
        /** ELIGIBLE | LIMITED | INELIGIBLE | UNKNOWN | NOT_CONFIGURED */
        public final String eligibility;
        /** For descriptive analyses (G3 style) where it differs; otherwise equal to eligibility. */
        public final String descriptive;
        public final String reason;
        /**
         * CHG-413 (R02 12.3 "multiple active conditions", H10): every condition that reaches the signal, worst first -
         * {@link #reason} is only the worst; a second condition (an M beside an F, an S beside a C) is kept, never erased.
         */
        public final java.util.List<String> conditions;

        Result(String eligibility, String descriptive, String reason) {
            this(eligibility, descriptive, reason, java.util.Collections.singletonList(reason));
        }

        Result(String eligibility, String descriptive, String reason, java.util.List<String> conditions) {
            this.eligibility = eligibility;
            this.descriptive = descriptive;
            this.reason = reason;
            java.util.List<String> c = new java.util.ArrayList<>();
            for (String x : conditions) if (x != null && !NOT_CONDITIONS.contains(x) && !c.contains(x)) c.add(x);
            this.conditions = c;
        }
    }

    /** Reasons that are not an active condition on the signal (nothing active, or a flag on another variable). */
    static final java.util.Set<String> NOT_CONDITIONS = new java.util.HashSet<>(java.util.Arrays.asList(
            "NO_ACTIVE_DIAGNOSTIC", "FLAG_ON_INDEPENDENT_VARIABLE", "NO_BINDING"));

    private HealthEligibilityPolicy() {
    }

    public static Result notConfigured() {
        return new Result("NOT_CONFIGURED", "NOT_CONFIGURED", "NO_BINDING");
    }

    public static Result evaluate(HealthInterval i, String signalId) {
        return evaluate(i, signalId, null);
    }

    /**
     * @param variableId the device output this signal reads (the binding's variable map), or null when the binding does
     *                   not say (PRM: the whole device)
     */
    public static Result evaluate(HealthInterval i, String signalId, String variableId) {
        if (i == null) return new Result("UNKNOWN", "UNKNOWN", "NO_INTERVAL");
        String collection = i.collectionState == null ? "UNKNOWN" : i.collectionState;
        if (!"VERIFIED".equals(collection)) {
            // stale snapshot, lost collection, source offline: no implied healthy clearance
            return new Result("LIMITED", "LIMITED", collection);
        }
        if (i.diagnostics == null || i.diagnostics.isEmpty()) {
            return row(i.activeFlags, i.affectedVariableIds, i.measurementImpact, i.stateComplete, signalId, variableId);
        }
        // CHG-300 (H2.1 fault 2): every diagnostic on its own, the worst wins - a whole-device failure is never cancelled
        // by a second diagnostic naming another variable. Flags of the state that no diagnostic carries hit the whole device.
        java.util.Set<String> carried = new java.util.HashSet<>();
        java.util.List<Result> all = new java.util.ArrayList<>();
        for (HealthInterval.DiagnosticFlags d : i.diagnostics) {
            carried.addAll(d.flags);
            all.add(row(d.flags, d.affectedVariableIds, d.measurementImpact, true, signalId, variableId));
        }
        java.util.List<String> loose = new java.util.ArrayList<>();
        for (String f : i.activeFlags) if (!carried.contains(f)) loose.add(f);
        if (!loose.isEmpty()) {
            all.add(row(loose, java.util.Collections.emptyList(), i.measurementImpact, true, signalId, variableId));
        }
        if (!i.stateComplete) all.add(new Result("LIMITED", "LIMITED", "STATE_INCOMPLETE"));
        Result worst = null;
        for (Result r : all) worst = worse(worst, r);
        // CHG-413: the worst decides the eligibility; every condition stays listed, worst first
        all.sort((a, b) -> Integer.compare(rank(b), rank(a)));
        java.util.List<String> conditions = new java.util.ArrayList<>();
        for (Result r : all) conditions.addAll(r.conditions);
        return new Result(worst.eligibility, worst.descriptive, worst.reason, conditions);
    }

    /**
     * CHG-300 (H2.1 fault 3): whether a diagnostic reaches this signal. No variables named = the whole device; the
     * signal itself or the binding's variable named = yes; only OTHER signals of the same loop named (CPA signal ids,
     * {@code <loop>.<role>}) = no. Any other name is a device variable CPA cannot place, so it counts as affecting the
     * signal: an unknown output never reads healthy.
     */
    static boolean affects(java.util.List<String> affected, String signalId, String variableId) {
        if (affected == null || affected.isEmpty()) return true;
        if (signalId != null && affected.contains(signalId)) return true;
        if (variableId != null) return affected.contains(variableId);
        int dot = signalId == null ? -1 : signalId.lastIndexOf('.');
        String loopPrefix = dot < 0 ? null : signalId.substring(0, dot + 1);
        for (String v : affected) if (loopPrefix == null || v == null || !v.startsWith(loopPrefix)) return true;
        return false;
    }

    private static Result row(java.util.List<String> flags, java.util.List<String> affected, String impact, boolean complete,
                              String signalId, String variableId) {
        boolean affectsSignal = affects(affected, signalId, variableId);
        boolean f = flags.contains("F");
        boolean c = flags.contains("C");
        boolean s = flags.contains("S");
        boolean m = flags.contains("M");
        if ("INVALID".equals(impact) && (affectsSignal || flags.isEmpty())) {
            if (c && !f) return new Result("INELIGIBLE", "LIMITED", "C_TEST_ACTIVE");
            return new Result("INELIGIBLE", "INELIGIBLE", f ? "F_AFFECTS_SIGNAL" : "MEASUREMENT_INVALID");
        }
        if (f && affectsSignal) return new Result("INELIGIBLE", "INELIGIBLE", "F_AFFECTS_SIGNAL");
        if (c && affectsSignal) return new Result("INELIGIBLE", "LIMITED", "C_TEST_ACTIVE");
        if (s && affectsSignal) return new Result("LIMITED", "LIMITED", "S_DEGRADED");
        if ((f || c || s) && !affectsSignal) return new Result("ELIGIBLE", "ELIGIBLE", "FLAG_ON_INDEPENDENT_VARIABLE");
        if (m) {
            if ("DEGRADED".equals(impact)) return new Result("LIMITED", "LIMITED", "M_WITH_DEGRADED_MEASUREMENT");
            return new Result("ELIGIBLE", "ELIGIBLE", "M_CONTEXT_ONLY");
        }
        if ("UNKNOWN".equals(impact)) return new Result("LIMITED", "LIMITED", "IMPACT_UNKNOWN");
        if ("DEGRADED".equals(impact)) return new Result("LIMITED", "LIMITED", "MEASUREMENT_DEGRADED");
        if (flags.isEmpty() && complete) return new Result("ELIGIBLE", "ELIGIBLE", "NO_ACTIVE_DIAGNOSTIC");
        return new Result("LIMITED", "LIMITED", "STATE_INCOMPLETE");
    }

    private static int rank(Result r) {
        if (r == null) return -1;
        switch (r.eligibility) {
            case "INELIGIBLE": return 3;
            case "LIMITED": return 2;
            default: return "M_CONTEXT_ONLY".equals(r.reason) ? 1 : 0;
        }
    }

    private static Result worse(Result a, Result b) {
        return rank(b) > rank(a) ? b : a;
    }
}
