package com.ams.flink.cplm.response;

import java.io.Serializable;

/**
 * The G12 runtime settings (spec §2.4, §2.5, §2.7). Until Phase 3 delivers governed bundles these
 * come from job arguments with the spec's commissioning defaults and are recorded on every result
 * through the bundle hash, so what ran is never ambiguous. Units: seconds, EU, fractions.
 */
public final class ResponseJobConfig implements Serializable {
    private static final long serialVersionUID = 1L;

    /** Stable pre-event support required before a trigger (s). */
    public double preSupportS = 120;
    /** Shortest capture that may be qualified (s). */
    public double minCaptureS = 180;
    /** Longest capture; beyond it the event is CENSORED CAPTURE_MAX (s). */
    public double maxCaptureS = 4 * 3600;
    /** A source gap longer than this censors the capture (s). */
    public double maxGapS = 60;
    /** Tail dwell of stable output that closes a capture as settled (s). */
    public double tailDwellS = 120;
    /** The output must stay within this band (EU) over the tail dwell to count as settled. */
    public double stableBandEu = 0.5;
    /** Trigger floor for a reference / input step (EU). */
    public double stepMinInputEu = 1.0;
    /** Trigger as a fraction of the declared span. */
    public double stepMinSpanFraction = 0.01;
    /** Robust-noise multiplier for the trigger. */
    public double noiseMultiplier = 4;
    /** Persistence a new level must show before it is an event (s). */
    public double eventDwellS = 30;
    /** Ramp classification: minimum slope (EU/s) and duration (s). */
    public double rampMinSlopeEuPerS = 0.02, rampMinDurationS = 120;
    /** Response-metric settings. */
    public double absSettlingBandEu = 0.1, relSettlingBand = 0.02, noiseFloorEu = 0.05, crossingDwellS = 5, minResponseEu = 0.5, targetBandEu = 0.5;
    /** Estimator settings (G12.delay_max_s, G12.tau_min_s, G12.tau_max_s, G12.gain_abs_max govern these). */
    public double delayGridS = 5, thetaMaxS = 600, tauMaxS = 7200, tauMinS = 0.5, gainAbsMax = 1e3;
    /** Wall-clock budget for one estimation (ms); exceeding it censors BUDGET_EXCEEDED, never a partial model. */
    public long fitBudgetMs = 20_000;
    /** Declared PV span for the trigger fraction when the profile declares none (EU). */
    public double fallbackSpanEu = 100;
    /** A held VP older than this is not the applied input (spec §2.7); u_applied falls back to OP. */
    public double vpMaxAgeS = com.ams.flink.cplm.CplmLoopDynamicsProfile.VP_MAX_AGE_S_DEFAULT;
    /** v2.5 (2G.1, NR-016): the smallest dead time the site needs resolved (s); a sample grid above it makes G12 LIMITED:BANDWIDTH. 0 = no claim. */
    public double delayMinS = 0;
    /** v2.5 (3A.2): the bundle-governed estimator budget (G12.fit_max_iterations / G12.fit_relative_tolerance). */
    public int fitMaxIterations = 200;
    public double fitRelativeTolerance = 1e-9;
    /** v2.5 (3A.2): the APPROVED closed-loop time constant for the SIMC advisory (G12.lambda_s); 0 = not approved (see lambdaRule). */
    public double lambdaS = 0;
    /**
     * CHG-214 (owner, 22 Nov: use the defaults until the SME confirms): without an approved λ, DEAD_TIME uses the model's own
     * dead time (SIMC "tight"); APPROVED_ONLY gives no advice until one is approved.
     */
    public String lambdaRule = "DEAD_TIME";
    /** CHG-212: the controller's scan period (s), recorded with the tuning; CENTUM's basic scan is 1 s. */
    public double controllerScanS = 1.0;
    /**
     * CHG-442: the longest routine-identification window of a cascade slave in CAS / RCAS (s), from its first set-point step
     * ({@link RoutineWindow}); it closes earlier when the PV settles. Bounded so the closed-loop fit stays within its budget.
     */
    public double routineWindowS = ROUTINE_WINDOW_S_DEFAULT;
    static final double ROUTINE_WINDOW_S_DEFAULT = 600;
    /**
     * CHG-443 (lab follow-up 20 Dec 2026). DEFAULT true: owner 20 Dec 2026 kept decision 22 Nov item 1 ("output moves in
     * Auto are kept", the only source of models at Marun), so by default the previous behaviour stands. false (strict rule) =
     * the controller's own output moves open no INPUT_TEST and an INPUT_TEST the capture made is not legal. Every capture mode is automatic
     * (closed loop: {@link #capturesIn} never takes a manual word, an unknown mode captures nothing), so those moves are
     * feedback, not an exogenous test (spec §2.4); job argument {@code --response-closed-loop-input-tests false}. true = the
     * previous behaviour exactly; deliberately not in {@link #bundleHash()}, so results under the default are the previous
     * release's, byte for byte.
     */
    public boolean closedLoopInputTests = true;
    /**
     * CHG-204: the loop's declared PV span (EU), NaN when the profile declares no usable range (today's values).
     * Set per loop by {@link #withProfileRanges}; the PV-side tolerances scale with it through {@link ResponseScale}.
     */
    public double pvSpanEu = Double.NaN;
    /** CHG-204: the settle band is at least this multiple of the loop's normal noise band before the step (4 x its noise sigma). */
    public double settleNoiseMultiplier = 1.5;
    /** CHG-204: the PV-unit properties ({@link ResponseScale#BUNDLE_EU_KEYS}) the governing bundle set - in loop units, never scaled. */
    public java.util.Set<String> bundleEuKeys = new java.util.HashSet<>();

    /** CHG-207: the valve is "at its limit" within this fraction of the OP span of either end. */
    public double actuatorLimitBandFraction = 0.01;
    /** CHG-207: the valve at its limit for this long (s) while an event is open censors it ACTUATOR_CONSTRAINT. */
    public double actuatorLimitDwellS = 10;
    /** CHG-207: the PV outside the operating region for this long (s) while an event is open censors it REGION_EXIT. */
    public double regionExitDwellS = 10;
    /** CHG-207: the OP range (EU); 0-100 when the profile declares none. Set per loop by {@link #withProfileRanges}. */
    public double opLowEu = 0, opHighEu = 100;
    /** CHG-207: the PV operating region from the loop profile; infinite = no region, no REGION_EXIT. */
    public double regionPvMin = Double.NEGATIVE_INFINITY, regionPvMax = Double.POSITIVE_INFINITY;
    /**
     * Owner decision 22 Nov 2026: the controller modes this job captures events in, canonical names (default AUT only).
     * Cascade is the next phase; adding it is this setting plus a resubmit. Leaving a capture mode censors the open event
     * MODE_TRANSFER, so AUT to CAS behaves like AUT to MAN. Deliberately not {@code CplmNormalizedSample.isAutoMode()}, which
     * also counts CAS for the KPIs and the short features.
     */
    public java.util.Set<String> captureModes = new java.util.HashSet<>(java.util.Set.of("AUT"));

    /**
     * CHG-260: every word of the mode vocabulary (contracts/mode-vocabulary/v1.json) that is not automatic - the nine words
     * of before plus TRK, PRD, O/S and OOS, which no default capture mode named anyway. A manual word never captures.
     */
    static final java.util.Set<String> MANUAL_MODES = com.ams.flink.cplm.ModeVocabulary.notAutomaticWords();

    /** A DCS mode string as one canonical name: the Auto and Cascade spellings collapse to AUT and CAS; null when blank. */
    public static String canonicalMode(String mode) {
        if (mode == null) return null;
        String m = mode.trim().toUpperCase(java.util.Locale.ROOT);
        switch (m) {
            case "": case "UNKNOWN": return null;
            case "AUT": case "AUTO": case "A": case "AUTOMATIC": return "AUT";
            case "CAS": case "CASC": case "CASCADE": return "CAS";
            case "SUP": case "SUPERVISORY": return "SUP";
            default: return m;
        }
    }

    /** True when this job captures events while the loop is in {@code mode}. A manual mode never qualifies. */
    public boolean capturesIn(String mode) {
        String m = canonicalMode(mode);
        return m != null && !MANUAL_MODES.contains(m) && captureModes != null && captureModes.contains(m);
    }

    public static ResponseJobConfig fromArgs(String[] args) {
        ResponseJobConfig c = new ResponseJobConfig();
        c.preSupportS = num(args, "g12-pre-support-s", c.preSupportS);
        c.minCaptureS = num(args, "g12-min-capture-s", c.minCaptureS);
        c.maxCaptureS = num(args, "g12-max-capture-s", c.maxCaptureS);
        c.maxGapS = num(args, "g12-max-gap-s", c.maxGapS);
        c.tailDwellS = num(args, "g12-tail-dwell-s", c.tailDwellS);
        c.stableBandEu = num(args, "g12-stable-band-eu", c.stableBandEu);
        c.stepMinInputEu = num(args, "g12-step-min-eu", c.stepMinInputEu);
        c.stepMinSpanFraction = num(args, "g12-step-min-span-fraction", c.stepMinSpanFraction);
        c.noiseMultiplier = num(args, "g12-noise-multiplier", c.noiseMultiplier);
        c.eventDwellS = num(args, "g12-event-dwell-s", c.eventDwellS);
        c.delayGridS = num(args, "g12-delay-grid-s", c.delayGridS);
        c.thetaMaxS = num(args, "g12-theta-max-s", c.thetaMaxS);
        c.tauMaxS = num(args, "g12-tau-max-s", c.tauMaxS);
        c.fitBudgetMs = (long) num(args, "g12-fit-budget-ms", c.fitBudgetMs);
        c.vpMaxAgeS = num(args, "g12-vp-max-age-s", c.vpMaxAgeS);
        c.delayMinS = num(args, "g12-delay-min-s", c.delayMinS);
        c.fitMaxIterations = (int) num(args, "g12-fit-max-iterations", c.fitMaxIterations);
        c.fitRelativeTolerance = num(args, "g12-fit-relative-tolerance", c.fitRelativeTolerance);
        c.lambdaS = num(args, "g12-lambda-s", c.lambdaS);
        c.tauMinS = num(args, "g12-tau-min-s", c.tauMinS);
        c.gainAbsMax = num(args, "g12-gain-abs-max", c.gainAbsMax);
        // final review M2: the CHG-204 / CHG-207 defaults are job arguments too, so a site value needs no new jar
        c.settleNoiseMultiplier = num(args, "g12-settle-noise-multiplier", c.settleNoiseMultiplier);
        c.actuatorLimitBandFraction = num(args, "g12-actuator-limit-band-fraction", c.actuatorLimitBandFraction);
        c.actuatorLimitDwellS = num(args, "g12-actuator-limit-dwell-s", c.actuatorLimitDwellS);
        c.regionExitDwellS = num(args, "g12-region-exit-dwell-s", c.regionExitDwellS);
        c.captureModes = modes(args, "response-capture-modes", c.captureModes);
        c.controllerScanS = num(args, "g12-controller-scan-s", c.controllerScanS);
        c.routineWindowS = num(args, "g12-routine-window-s", c.routineWindowS);
        c.closedLoopInputTests = "true".equalsIgnoreCase(text(args, "response-closed-loop-input-tests", "true").trim());
        String rule = text(args, "g12-lambda-rule", c.lambdaRule).trim().toUpperCase(java.util.Locale.ROOT);
        if ("DEAD_TIME".equals(rule) || "APPROVED_ONLY".equals(rule)) c.lambdaRule = rule;
        return c;
    }

    private static String text(String[] args, String key, String def) {
        for (int i = 0; i + 1 < args.length; i++) {
            String a = args[i].startsWith("--") ? args[i].substring(2) : args[i];
            if (a.equals(key)) return args[i + 1];
        }
        return def;
    }

    /** v2.5 (3C.1): the governing bundle's content hash when the settings came from a bundle; null = the job defaults (hash = settings hash). */
    public String governingBundleHash;

    /**
     * v2.5 (3C.1): these settings under a bundle - the bundle's G12.* values applied through
     * BundleProfileMapper on a copy of the job defaults, answering to the bundle's hash. The
     * capture that starts under it is pinned to it for its whole event.
     */
    public ResponseJobConfig underBundle(String bundleHash, java.util.Map<String, Double> g12Values) {
        ResponseJobConfig c = copy();
        if (g12Values != null && !g12Values.isEmpty()) {
            org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode n = new org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper().createObjectNode();
            for (java.util.Map.Entry<String, Double> e : g12Values.entrySet()) n.put(e.getKey(), e.getValue());
            com.ams.flink.cplm.config.BundleProfileMapper.apply(c, n);
            for (String key : ResponseScale.BUNDLE_EU_KEYS) if (g12Values.get(key) != null) c.bundleEuKeys.add(key);
        }
        c.governingBundleHash = bundleHash;
        return c;
    }

    /**
     * CHG-204: these settings on a loop with the profile's declared ranges (a copy). The PV span is taken only when
     * the range is declared and its span is finite and positive; anything else (bad registry data) is NaN, today's
     * values. A null profile leaves the ranges as they are.
     */
    public ResponseJobConfig withProfileRanges(com.ams.flink.cplm.CplmLoopDynamicsProfile p) {
        ResponseJobConfig c = copy();
        if (p == null) return c;
        c.pvSpanEu = declaredPvSpan(p);
        c.opLowEu = declaredOpLow(p);
        c.opHighEu = declaredOpHigh(p);
        c.regionPvMin = regionMin(p);
        c.regionPvMax = regionMax(p);
        return c;
    }

    /** CHG-204: the profile's usable declared PV span (EU) - the rule withProfileRanges applies - else NaN (also for no profile). */
    public static double declaredPvSpan(com.ams.flink.cplm.CplmLoopDynamicsProfile p) {
        if (p == null || !p.pvRangeDeclared) return Double.NaN;
        double span = p.pvEngMax - p.pvEngMin;
        return Double.isFinite(span) && span > 0 ? span : Double.NaN;
    }

    private static boolean opRangeUsable(com.ams.flink.cplm.CplmLoopDynamicsProfile p) {
        return p != null && p.opRangeDeclared && Double.isFinite(p.opEngMin) && Double.isFinite(p.opEngMax) && p.opEngMax > p.opEngMin;
    }

    /** CHG-207: the profile's declared OP low (EU), 0 when none or unusable. */
    public static double declaredOpLow(com.ams.flink.cplm.CplmLoopDynamicsProfile p) {
        return opRangeUsable(p) ? p.opEngMin : 0;
    }

    /** CHG-207: the profile's declared OP high (EU), 100 when none or unusable. */
    public static double declaredOpHigh(com.ams.flink.cplm.CplmLoopDynamicsProfile p) {
        return opRangeUsable(p) ? p.opEngMax : 100;
    }

    /**
     * CHG-207 final review M1: a region whose bounds are both finite with min >= max is bad registry data - no region, like an
     * unusable PV span. Taken as it is, every PV would be outside it and every event would censor REGION_EXIT.
     */
    private static boolean regionInvalid(com.ams.flink.cplm.CplmLoopDynamicsProfile p) {
        return Double.isFinite(p.regionPvMin) && Double.isFinite(p.regionPvMax) && p.regionPvMin >= p.regionPvMax;
    }

    /** CHG-207: the profile's operating-region lower PV bound; -infinity when none (or NaN, or an invalid region). */
    public static double regionMin(com.ams.flink.cplm.CplmLoopDynamicsProfile p) {
        return p == null || Double.isNaN(p.regionPvMin) || regionInvalid(p) ? Double.NEGATIVE_INFINITY : p.regionPvMin;
    }

    /** CHG-207: the profile's operating-region upper PV bound; +infinity when none (or NaN, or an invalid region). */
    public static double regionMax(com.ams.flink.cplm.CplmLoopDynamicsProfile p) {
        return p == null || Double.isNaN(p.regionPvMax) || regionInvalid(p) ? Double.POSITIVE_INFINITY : p.regionPvMax;
    }

    /** CHG-207: true when these settings carry exactly the ranges this profile declares (no copy, per sample). */
    public boolean sameRangesAs(com.ams.flink.cplm.CplmLoopDynamicsProfile p) {
        return samePvSpan(declaredPvSpan(p)) && Double.compare(opLowEu, declaredOpLow(p)) == 0 && Double.compare(opHighEu, declaredOpHigh(p)) == 0
                && Double.compare(regionPvMin, regionMin(p)) == 0 && Double.compare(regionPvMax, regionMax(p)) == 0;
    }

    /** CHG-204: true when these settings carry this PV span (NaN equals NaN: both undeclared). */
    public boolean samePvSpan(double spanEu) {
        return Double.compare(pvSpanEu, spanEu) == 0;
    }

    /** CHG-204: true when both settings carry the same loop ranges. */
    public boolean sameRanges(ResponseJobConfig other) {
        return other != null && samePvSpan(other.pvSpanEu) && Double.compare(opLowEu, other.opLowEu) == 0 && Double.compare(opHighEu, other.opHighEu) == 0
                && Double.compare(regionPvMin, other.regionPvMin) == 0 && Double.compare(regionPvMax, other.regionPvMax) == 0;
    }

    public ResponseJobConfig copy() {
        ResponseJobConfig c = new ResponseJobConfig();
        c.preSupportS = preSupportS; c.minCaptureS = minCaptureS; c.maxCaptureS = maxCaptureS; c.maxGapS = maxGapS; c.tailDwellS = tailDwellS;
        c.stableBandEu = stableBandEu; c.stepMinInputEu = stepMinInputEu; c.stepMinSpanFraction = stepMinSpanFraction; c.noiseMultiplier = noiseMultiplier;
        c.eventDwellS = eventDwellS; c.rampMinSlopeEuPerS = rampMinSlopeEuPerS; c.rampMinDurationS = rampMinDurationS;
        c.absSettlingBandEu = absSettlingBandEu; c.relSettlingBand = relSettlingBand; c.noiseFloorEu = noiseFloorEu; c.crossingDwellS = crossingDwellS;
        c.minResponseEu = minResponseEu; c.targetBandEu = targetBandEu; c.delayGridS = delayGridS; c.thetaMaxS = thetaMaxS; c.tauMaxS = tauMaxS;
        c.tauMinS = tauMinS; c.gainAbsMax = gainAbsMax; c.fitBudgetMs = fitBudgetMs; c.fallbackSpanEu = fallbackSpanEu; c.vpMaxAgeS = vpMaxAgeS;
        c.delayMinS = delayMinS; c.fitMaxIterations = fitMaxIterations; c.fitRelativeTolerance = fitRelativeTolerance; c.lambdaS = lambdaS;
        c.pvSpanEu = pvSpanEu; c.settleNoiseMultiplier = settleNoiseMultiplier;
        c.actuatorLimitBandFraction = actuatorLimitBandFraction; c.actuatorLimitDwellS = actuatorLimitDwellS; c.regionExitDwellS = regionExitDwellS;
        c.opLowEu = opLowEu; c.opHighEu = opHighEu; c.regionPvMin = regionPvMin; c.regionPvMax = regionPvMax;
        c.bundleEuKeys = bundleEuKeys == null ? new java.util.HashSet<>() : new java.util.HashSet<>(bundleEuKeys);
        c.captureModes = captureModes == null ? new java.util.HashSet<>(java.util.Set.of("AUT")) : new java.util.HashSet<>(captureModes);
        c.lambdaRule = lambdaRule;
        c.controllerScanS = controllerScanS;
        c.routineWindowS = routineWindowS;
        c.closedLoopInputTests = closedLoopInputTests;
        c.governingBundleHash = governingBundleHash;
        return c;
    }

    /** The bundle identity of a G12 result: the governing bundle's content hash, else a stable content hash of the settings (spec §1.6 / R26). */
    public String bundleHash() {
        if (governingBundleHash != null && !governingBundleHash.isEmpty()) return governingBundleHash;
        String canonical = "g12|" + preSupportS + "|" + minCaptureS + "|" + maxCaptureS + "|" + maxGapS + "|" + tailDwellS + "|" + stableBandEu
                + "|" + stepMinInputEu + "|" + stepMinSpanFraction + "|" + noiseMultiplier + "|" + eventDwellS + "|" + rampMinSlopeEuPerS + "|" + rampMinDurationS
                + "|" + absSettlingBandEu + "|" + relSettlingBand + "|" + noiseFloorEu + "|" + crossingDwellS + "|" + minResponseEu + "|" + targetBandEu
                + "|" + delayGridS + "|" + thetaMaxS + "|" + tauMaxS + "|" + fitBudgetMs + "|" + vpMaxAgeS + "|" + delayMinS
                + "|" + fitMaxIterations + "|" + fitRelativeTolerance + "|" + lambdaS + "|" + tauMinS + "|" + gainAbsMax
                + "|" + pvSpanEu + "|" + settleNoiseMultiplier
                + "|" + actuatorLimitBandFraction + "|" + actuatorLimitDwellS + "|" + regionExitDwellS + "|" + opLowEu + "|" + opHighEu
                + "|" + regionPvMin + "|" + regionPvMax
                + "|modes=" + String.join(",", new java.util.TreeSet<>(captureModes == null ? java.util.Set.of("AUT") : captureModes))
                + "|lambda=" + lambdaRule + "|scan=" + controllerScanS
                + (routineWindowS != ROUTINE_WINDOW_S_DEFAULT ? "|routine=" + routineWindowS : "");   // CHG-442: the default keeps every hash
        return "g12:" + com.ams.flink.cplm.identity.ProfileHash.sha256Prefix(canonical, 16);
    }

    /** A comma list of capture modes, canonical, manual modes dropped; missing, blank or nothing left keeps {@code def}. */
    private static java.util.Set<String> modes(String[] args, String key, java.util.Set<String> def) {
        for (int i = 0; i + 1 < args.length; i++) {
            String a = args[i].startsWith("--") ? args[i].substring(2) : args[i];
            if (!a.equals(key)) continue;
            java.util.Set<String> out = new java.util.HashSet<>();
            for (String part : args[i + 1].split(",")) {
                String m = canonicalMode(part);
                if (m != null && !MANUAL_MODES.contains(m)) out.add(m);
            }
            return out.isEmpty() ? def : out;
        }
        return def;
    }

    private static double num(String[] args, String key, double def) {
        for (int i = 0; i + 1 < args.length; i++) {
            String a = args[i].startsWith("--") ? args[i].substring(2) : args[i];
            if (a.equals(key)) {
                try {
                    return Double.parseDouble(args[i + 1]);
                } catch (NumberFormatException e) {
                    return def;
                }
            }
        }
        return def;
    }
}
