package com.ams.flink.cplm;

import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.structure.PairAssessment;
import com.ams.flink.cplm.structure.RoleVerdict;
import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.fusion.BlockingExclusions;
import com.ams.flink.cplm.fusion.Confirmation;
import com.ams.flink.cplm.fusion.DiagnosisBands;
import com.ams.flink.cplm.fusion.FamilyOutcome;
import com.ams.flink.cplm.fusion.FusionEvidence;
import com.ams.flink.cplm.fusion.FusionInputs;
import com.ams.flink.cplm.fusion.FusionVerdictV2;
import com.ams.flink.cplm.fusion.Recommendations;
import com.ams.flink.cplm.fusion.VerdictAssembly;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.List;

/**
 * Stage 3 - Gate fusion (Gates 12-15): join of short + long feature records.
 *
 * <p>Calculation v3.0.0 - loop-type / dynamic-class aware decision grammar: blocking
 * exclusions first, multi-evidence stiction rule, geometry never alone on FAST_SELF_REG,
 * optional temporal persistence.
 *
 * <p>v2.5 (1E.1, spec v6 R02/R07): the verdict separates what was OBSERVED
 * ({@link FusionEvidence} / observations), what is HYPOTHESISED (hypotheses) and what is
 * CONFIRMED ({@link Confirmation}, a fault-scoped claim needing positive evidence). VP presence
 * confirms nothing; the confirmation cap applies to a final-element claim only. This class is
 * the orchestrator; the stages live in {@code com.ams.flink.cplm.fusion}.
 */
public final class CplmGateFusionEngine implements Serializable {

    private CplmGateFusionEngine() {
    }

    public static CplmGateResult fuse(CplmShortFeatureResult shortF, CplmLongDiagnosticsResult longD) {
        return fuse(shortF, longD, false, false, null);
    }

    public static CplmGateResult fuse(
            CplmShortFeatureResult shortF,
            CplmLongDiagnosticsResult longD,
            boolean hasStepTestEvidence,
            boolean hasPeerLinks) {
        return fuse(shortF, longD, hasStepTestEvidence, hasPeerLinks, null);
    }

    /**
     * @param hasStepTestEvidence true when approved step-test metadata is bound to the loop
     * @param hasPeerLinks        true when peer/upstream tags or graph links exist
     * @param profileOrNull       optional dynamics profile; resolved from loopId/loopType when null
     */
    public static CplmGateResult fuse(
            CplmShortFeatureResult shortF,
            CplmLongDiagnosticsResult longD,
            boolean hasStepTestEvidence,
            boolean hasPeerLinks,
            CplmLoopDynamicsProfile profileOrNull) {
        return fuse(shortF, longD, hasStepTestEvidence, hasPeerLinks, profileOrNull, null);
    }

    /**
     * v2.5 (Task 1D.5, R11): as above, plus the fast-path conditions open as of this slice
     * (see {@link FusionInputs#applyOpenConditions}).
     *
     * @param openConditions summary of the conditions open for this loop; null/none = no fast evidence
     */
    public static CplmGateResult fuse(
            CplmShortFeatureResult shortF,
            CplmLongDiagnosticsResult longD,
            boolean hasStepTestEvidence,
            boolean hasPeerLinks,
            CplmLoopDynamicsProfile profileOrNull,
            OpenConditions openConditions) {
        return fuse(shortF, longD, hasStepTestEvidence, hasPeerLinks, profileOrNull, openConditions, HealthLanes.none());
    }

    /**
     * v2.5 (Task 1H.5, R15): as above, plus the Instrumental health lanes - the per-role
     * eligibility the context job decided (spec v6 §4.6). A PV under a fault affecting the
     * measurement (INELIGIBLE) excludes the window; LIMITED and not-configured are flagged on
     * the verdict and carried verbatim in {@code health_lanes}. Absence of health is never OK.
     *
     * @param healthLanes latest context per role; null/none = no Instrumental context configured
     */
    public static CplmGateResult fuse(
            CplmShortFeatureResult shortF,
            CplmLongDiagnosticsResult longD,
            boolean hasStepTestEvidence,
            boolean hasPeerLinks,
            CplmLoopDynamicsProfile profileOrNull,
            OpenConditions openConditions,
            HealthLanes healthLanes) {
        CplmGateResult r = com.ams.flink.cplm.fusion.HealthVerdict.finish(   // CHG-303: a no-op unless health is enforced
                fuseCore(shortF, longD, hasStepTestEvidence, hasPeerLinks, profileOrNull, openConditions, healthLanes), healthLanes);
        if (r.normalMode == null && r.cascade == null && r.structure == null) return r;   // CHG-265/266/360: as today
        CplmLoopDynamicsProfile profile = profileOrNull != null ? profileOrNull
                : CplmDynamicsParameterSetSupport.resolveDefault(r.loopId, firstNonEmpty(longD.loopType, shortF.loopType), null);
        return com.ams.flink.cplm.structure.TypeVerdict.finish(RoleVerdict.finish(r, profile), profile);
    }

    private static CplmGateResult fuseCore(
            CplmShortFeatureResult shortF,
            CplmLongDiagnosticsResult longD,
            boolean hasStepTestEvidence,
            boolean hasPeerLinks,
            CplmLoopDynamicsProfile profileOrNull,
            OpenConditions openConditions,
            HealthLanes healthLanes) {
        CplmGateResult result = new CplmGateResult();
        result.loopId = longD.loopId != null ? longD.loopId : shortF.loopId;
        String loopType = firstNonEmpty(longD.loopType, shortF.loopType);
        CplmLoopDynamicsProfile profile = profileOrNull != null
                ? profileOrNull
                : CplmDynamicsParameterSetSupport.resolveDefault(result.loopId, loopType, null);
        stampProfile(result, profile, longD);
        stampWindow(result, shortF, longD);
        com.ams.flink.cplm.identity.ResultIdentity.stamp(result, longD, profile);

        FusionInputs.copyShort(result, shortF, longD);
        FusionInputs.copyLong(result, shortF, longD);
        OpenConditions oc = openConditions != null ? openConditions : OpenConditions.none();
        FusionInputs.applyOpenConditions(result, longD, oc);
        HealthLanes hl = healthLanes != null ? healthLanes : HealthLanes.none();
        result.healthLanes = hl;
        if (!hl.configured() && !result.observabilityFlags.contains("HEALTH_NOT_CONFIGURED")) {
            result.observabilityFlags.add("HEALTH_NOT_CONFIGURED");
        }
        if (hl.anyLimited() && !result.observabilityFlags.contains("HEALTH_LIMITED")) {
            result.observabilityFlags.add("HEALTH_LIMITED");
        }
        com.ams.flink.cplm.fusion.HealthVerdict.flags(result, hl);          // CHG-303: effect flags (enforced H2 lanes only)

        // P1-10: stamp the provenance of the long-tier metrics copied above
        // BEFORE any early return, so every row carries it.
        result.longMetricsQualified =
                shortF.sufficientData && !"FAIL".equalsIgnoreCase(shortF.gate0Status);
        // v2.5 (2F.1): the long tier's G13 analysis identity rides the fused row even when the window is
        // excluded below - an excluded window reads NOT_EVALUATED with the analysis state and reason, never
        // "LEGACY_FLAG_ONLY" (that label is reserved for a long row that carries no analysis at all).
        carryInteractionIdentity(result, longD);
        PairAssessment pair = RoleVerdict.carry(result, longD);             // CHG-266: null outside a cascade

        if (!shortF.sufficientData) {
            return BlockingExclusions.insufficientData(result);
        }

        // --- BLOCKING exclusions (calc v3) ---
        if ("FAIL".equalsIgnoreCase(shortF.gate0Status)) {
            return BlockingExclusions.block(result, "EXCLUDED_DATA_QUALITY", "G0 data quality FAIL");
        }
        if (RoleVerdict.excluded(pair)) return RoleVerdict.exclude(result, pair);   // CHG-264: cascade state
        if (com.ams.flink.cplm.structure.TypeVerdict.excluded(result)) return com.ams.flink.cplm.structure.TypeVerdict.exclude(result);
        if ("EXCLUDED".equalsIgnoreCase(shortF.gate1Status)) {
            return BlockingExclusions.block(result, "EXCLUDED_MODE", "G1 mode/service EXCLUDED");
        }
        if (!shortF.operatingRegionValid || "FAIL".equalsIgnoreCase(shortF.gate2rStatus)) {
            return BlockingExclusions.block(result, "EXCLUDED_OPERATING_REGION", "G2r operating region invalid");
        }
        // v2.5 R15 (§4.6): a fault affecting the PV measurement makes the window undiagnosable.
        if (hl.pvIneligible()) {
            return BlockingExclusions.block(result, "EXCLUDED_INSTRUMENT_HEALTH",
                    "PV instrument INELIGIBLE: " + hl.pvReason());
        }
        // v2.5 R08: a freeze EPISODE is evidence (G11 WARN, retained); only a MATERIAL freeze
        // (>= 60 s AND >= 10 % of the window - the P1-1 rule) excludes the window.
        if (longD.freezeMaterial) {
            return BlockingExclusions.block(result, "EXCLUDED_SENSOR", "G11 sensor freeze dominant");
        }

        stampContextGates(result, hasStepTestEvidence, hasPeerLinks, longD);
        // v2.5 (2G.1, NR-016): the acquisition grid's verdict on G5/G6/G12 rides the fused row; a LIMITED
        // method is flagged so the reader sees BANDWIDTH next to the gate, never a silently weaker claim.
        if (longD.methodEligibility != null) {
            result.methodEligibility = new java.util.LinkedHashMap<>(longD.methodEligibility);
            if (com.ams.flink.cplm.engine.MethodEligibility.anyLimited(longD.methodEligibility) && !result.observabilityFlags.contains("BANDWIDTH_LIMITED")) {
                result.observabilityFlags.add("BANDWIDTH_LIMITED");
            }
        }

        boolean hasVp = longD.hasVp;
        result.vpAvailable = hasVp;
        // CHG-088: a missing VP is a data gap only when the loop is expected to have one.
        boolean vpGap = !hasVp && !profile.vpDeclaredAbsent();
        if (vpGap && !result.observabilityFlags.contains("NO_VP")) {
            result.observabilityFlags.add("NO_VP");
        }
        // v2.5 R02: G14 is a fault-scoped confirmation from MEASURED VP tracking, never from
        // VP presence. Its cap applies to a final-element claim only; the status is set once
        // the family is known (NOT_APPLICABLE for symptom families).
        Confirmation conf = Confirmation.evaluate(longD, profile);
        double g14Cap = conf.capForFinalElement();
        result.g14ConfidenceCap = g14Cap;
        FusionVerdictV2 v2 = result.verdictV2;

        FusionEvidence ev = FusionEvidence.evaluate(result, longD, profile, hasPeerLinks);
        RoleVerdict.restrict(ev, result, pair);                             // CHG-266/267: role + masks
        com.ams.flink.cplm.structure.TypeVerdict.restrict(ev, result, profile);   // CHG-360..363: Phase 5 masks
        com.ams.flink.cplm.fusion.HealthVerdict.restrict(ev, result, hl);   // CHG-303: failed positioner = no valve family
        VerdictAssembly.assemble(v2, ev, result, longD, oc, profile);
        result.stictionQualified = ev.stictionQualified;
        result.oscillationQualified = ev.oscillationQualified || ev.oscillationEvidence;
        result.effortQualified = ev.effortQualified;
        result.geometryQualified = ev.geometrySelectable;
        FamilyOutcome.recordDisqualifiers(result, ev, profile);

        String[] names = {"stiction", "oscillation", "effort", "geometry"};
        double[] scores = {ev.familyStiction, ev.familyOscillation, ev.familyEffort, ev.familyGeometry};
        boolean[] qualified = {ev.stictionQualified, ev.oscillationQualified, ev.effortQualified, ev.geometrySelectable};

        boolean anyQualified = false;
        for (boolean q : qualified) {
            if (q) {
                anyQualified = true;
                break;
            }
        }

        if (!anyQualified) {
            FamilyOutcome.noFamily(result, v2, conf, vpGap);
            result.recommendation = result.insufficientEvidenceReason
                    + (result.observabilityFlags.contains("AT_LIMIT") ? " Find out why the valve stays at its limit." : vpGap ? " Bind VP or obtain a valid oscillation period before diagnosing."
                             : " Obtain a valid oscillation period before diagnosing.");
            result.statusReason = String.format(
                    "selected_family=NONE, family_score=0.000, weighted=%.3f, confidence=0.000, G14_cap=%.2f, reasons=%s",
                    ev.weightedRaw, g14Cap, String.join("; ", result.familyDisqualifiers));
            return result;
        }

        String selected = "NONE";
        double familyScore = 0;
        double best = -1;
        for (int i = 0; i < names.length; i++) {
            if (!qualified[i]) continue;
            if (scores[i] > best) {
                best = scores[i];
                selected = names[i];
                familyScore = scores[i];
            }
        }

        // Hard rule: never allow geometry as sole selected family when forbidden.
        if ("geometry".equals(selected) && profile.isGeometryDecisiveForbidden()) {
            if (!ev.geometryPrereqsMet || !ev.stictionQualified) {
                result.familyDisqualifiers.add("geometry:GEOMETRY_ALONE_FORBIDDEN");
                FamilyOutcome.noFamily(result, v2, conf, vpGap);
                result.recommendation = result.insufficientEvidenceReason
                        + " Geometry alone cannot diagnose valve nonlinearity on this loop class.";
                result.statusReason = String.format(
                        "selected_family=NONE, GEOMETRY_ALONE_FORBIDDEN, class=%s, G14_cap=%.2f",
                        profile.loopClass.name(), g14Cap);
                return result;
            }
        }

        result.selectedFamily = selected;
        result.familyScore = familyScore;
        // v2.5 R02: the confirmation (and its cap) applies to a FINAL-ELEMENT claim only.
        boolean finalElementClaim = "stiction".equals(selected) || "geometry".equals(selected);
        double finalConfidence = Math.min(familyScore, finalElementClaim ? g14Cap : 1.0);
        result.confidence = finalConfidence;
        result.gate14Status = finalElementClaim ? conf.state : "NOT_APPLICABLE";
        v2.confirmation = finalElementClaim ? conf : conf.notApplicable();
        if (finalElementClaim && "CONTRADICTED".equals(conf.state)) {
            result.observabilityFlags.add("VP_TRACKING_CONTRADICTS");
            v2.hypothesis("STICTION").contradictions.add("VP_TRACKING_HEALTHY");
            v2.hypothesis("STICTION").settle();   // CHG-095: a contradiction now makes an unqualified one DISQUALIFIED
        }
        v2.leadingHypothesis = DiagnosisBands.leadingHypothesisFor(selected, ev.disturbanceContext);

        DiagnosisBands.apply(result, finalConfidence, DiagnosisBands.familyLabel(selected), result.gate14Status);

        result.recommendation = Recommendations.of(v2.leadingHypothesis, result.gate15Status, hasVp, vpGap);   // CHG-094

        result.statusReason = String.format(
                "selected_family=%s, family_score=%.3f, weighted=%.3f, confidence=%.3f, G14_cap=%.2f, class=%s, profile=%s",
                selected, familyScore, ev.weightedRaw, finalConfidence, g14Cap,
                profile.loopClass.name(), profile.gateProfileId);

        return result;
    }

    private static void stampProfile(CplmGateResult result, CplmLoopDynamicsProfile profile, CplmLongDiagnosticsResult longD) {
        result.calculationVersion = profile.calculationVersion;
        result.dynamicsProfileVersion = profile.dynamicsProfileVersion;
        result.dynamicsClass = profile.loopClass.name();
        result.profileSource = profile.profileSource.name();
        result.gateProfileId = profile.gateProfileId;
        result.dynamicClass = profile.dynamicClass.name();
        result.stictionSignal = longD.stictionSignal != null && !longD.stictionSignal.isEmpty()
                ? longD.stictionSignal
                : profile.stictionSignal();
        result.persistenceWindowsRequired = profile.persistenceWindows;
        result.recoverySupportS = profile.recoverySupportS;
        if (longD.configurationVersion != null && !longD.configurationVersion.isEmpty()) {
            result.configurationVersion = longD.configurationVersion;
        }
    }

    private static void stampWindow(CplmGateResult result, CplmShortFeatureResult shortF, CplmLongDiagnosticsResult longD) {
        result.windowKind = longD.windowKind != null ? longD.windowKind : shortF.windowKind;
        result.windowStartMs = longD.windowStartMs > 0 ? longD.windowStartMs : shortF.windowStartMs;
        result.windowEndMs = longD.windowEndMs > 0 ? longD.windowEndMs : shortF.windowEndMs;
        result.samplePeriodSec = longD.samplePeriodSec > 0 ? longD.samplePeriodSec : shortF.samplePeriodSec;
        result.expectedSampleCount = shortF.expectedSampleCount;
        result.sampleCount = longD.sampleCount > 0 ? longD.sampleCount : shortF.sampleCount;
        // CHG-226: the Long buffer's coverage rides the verdict as is (null on evaluations and replays: not published)
        result.coverageFromMs = longD.coverageFromMs;
        result.warmingUp = longD.warmingUp;
        // v2.5 R10: the support this verdict rests on - accepted samples x period, never more than the window.
        long spanMs = Math.max(0, result.windowEndMs - result.windowStartMs);
        long bySamples = result.samplePeriodSec > 0 ? (long) (result.sampleCount * result.samplePeriodSec * 1000.0) : spanMs;
        result.qualifiedSupportMs = Math.max(0, Math.min(spanMs, bySamples));
    }

    /**
     * G12 stays a legacy flag on the fused row (the response job owns the real G12, event-keyed).
     * G13 (v2.5 2F.1, R09) is the long tier's aligned peer analysis: INTERACTION_DETECTED -> WARN,
     * NO_INTERACTION -> PASS, UNAVAILABLE / NOT_CONFIGURED -> NOT_EVALUATED with the reason. A long
     * row without the analysis keeps the legacy link flag, labelled LEGACY_FLAG_ONLY, and that
     * flag never drives a verdict.
     */
    private static void carryInteractionIdentity(CplmGateResult result, CplmLongDiagnosticsResult longD) {
        // the acquisition grid's verdict on G5/G6/G12 (2G.1) is a fact about the data source, not about this window's
        // outcome: it rides every fused row, excluded or not (lab finding: excluded rows carried an empty map)
        if (longD != null && longD.methodEligibility != null && !longD.methodEligibility.isEmpty()) {
            result.methodEligibility = new java.util.LinkedHashMap<>(longD.methodEligibility);
        }
        com.ams.flink.cplm.engine.InteractionSummary ia = longD == null ? null : longD.interaction;
        if (ia == null) return;
        result.interaction = ia;
        result.gate13Method = ia.methodId;
        result.gate13Reason = ia.reason;
        result.hasPeerLinks = !ia.peers.isEmpty();
    }

    private static void stampContextGates(CplmGateResult result, boolean hasStepTestEvidence, boolean hasPeerLinks, CplmLongDiagnosticsResult longD) {
        com.ams.flink.cplm.engine.InteractionSummary ia = longD == null ? null : longD.interaction;
        result.interaction = ia;
        if (ia != null) {
            result.gate13Method = ia.methodId;
            result.gate13Reason = ia.reason;
            result.hasPeerLinks = !ia.peers.isEmpty();
            switch (ia.state) {
                case "INTERACTION_DETECTED":
                    result.gate13Status = "WARN";
                    if (!result.observabilityFlags.contains("INTERACTION_DETECTED")) result.observabilityFlags.add("INTERACTION_DETECTED");
                    break;
                case "NO_INTERACTION":
                    result.gate13Status = "PASS";
                    break;
                case "NOT_CONFIGURED":
                    result.gate13Status = "NOT_EVALUATED";
                    if (!result.observabilityFlags.contains("NO_UPSTREAM_LINKS")) result.observabilityFlags.add("NO_UPSTREAM_LINKS");
                    break;
                default:
                    result.gate13Status = "NOT_EVALUATED";
                    if (!result.observabilityFlags.contains("PEER_UNOBSERVED")) result.observabilityFlags.add("PEER_UNOBSERVED");
            }
        } else {
            result.gate13Method = "LEGACY_FLAG_ONLY";
            result.gate13Reason = hasPeerLinks ? "LINK_FLAG_ONLY_NO_ANALYSIS" : "NO_UPSTREAM_LINKS";
            result.gate13Status = "NOT_EVALUATED";
            result.hasPeerLinks = hasPeerLinks;
            String flag = hasPeerLinks ? "G13_LEGACY_FLAG_ONLY" : "NO_UPSTREAM_LINKS";
            if (!result.observabilityFlags.contains(flag)) result.observabilityFlags.add(flag);
        }
        if (hasStepTestEvidence) {
            result.gate12Status = "PASS";
            result.hasStepTestEvidence = true;
        } else {
            result.gate12Status = "NOT_EVALUATED";
            result.hasStepTestEvidence = false;
            if (!result.observabilityFlags.contains("NO_STEP_TEST")) {
                result.observabilityFlags.add("NO_STEP_TEST");
            }
        }
    }

    /**
     * Apply temporal persistence: SUSPECTED/CONFIRMED require multi-window agreement.
     * Single-window evidence is capped at DETECTED unless persistence is satisfied.
     * CHG-421 (R02 15.1, item M6): the votes are DISJOINT evaluation intervals ({@link
     * com.ams.flink.cplm.fusion.PersistenceHistory}): overlapping sliding windows and re-fired windows are not extra votes.
     *
     * @param priorFamilies the kind's history, {@code family|startMs|endMs} entries (excluding current)
     */
    public static CplmGateResult applyPersistence(
            CplmGateResult result,
            List<String> priorFamilies,
            CplmLoopDynamicsProfile profileOrNull) {
        if (result == null) return null;
        CplmLoopDynamicsProfile profile = profileOrNull != null
                ? profileOrNull
                : CplmDynamicsParameterSetSupport.resolveDefault(result.loopId, null, null);
        int need = Math.max(1, profile.persistenceMinAgree);
        int window = Math.max(need, profile.persistenceWindows);
        result.persistenceWindowsRequired = window;

        String current = result.selectedFamily;
        if (current == null || "NONE".equals(current)) {
            result.persistenceAgreeCount = 0;
            result.persistenceSatisfied = true;
            return result;
        }

        int agree = com.ams.flink.cplm.fusion.PersistenceHistory.agreeing(
                current, result.windowStartMs, result.windowEndMs, priorFamilies, window);
        result.persistenceAgreeCount = agree;
        boolean satisfied = agree >= need;
        result.persistenceSatisfied = satisfied;

        if (!satisfied && Recommendations.bandOf(result.gate15Status) != null) {
            // Cap single-window calls at DETECTED (any band: G15 named every band SUSPECTED before CHG-094).
            result.diagnosis = "DETECTED_" + DiagnosisBands.familyLabel(result.selectedFamily);
            result.gate15Status = "DETECTED";
            result.severity = "LOW";
            result.recommendation = Recommendations.of(result.verdictV2.leadingHypothesis, "DETECTED",
                    result.vpAvailable, result.observabilityFlags.contains("NO_VP"));
            if (result.confidence > 0.54) {
                result.confidence = 0.54;
            }
            result.statusReason = (result.statusReason == null ? "" : result.statusReason)
                    + String.format("; persistence_cap agree=%d/%d", agree, need);
            result.observabilityFlags.add("PERSISTENCE_CAP");
        }
        return result;
    }

    private static String firstNonEmpty(String a, String b) {
        if (a != null && !a.trim().isEmpty()) return a;
        if (b != null && !b.trim().isEmpty()) return b;
        return null;
    }

    public static CplmGateResult fuseFromSamples(
            List<CplmNormalizedSample> samples, long windowStartMs, long windowEndMs, String windowKind) {
        return fuseFromSamples(samples, windowStartMs, windowEndMs, windowKind, false, false, null);
    }

    public static CplmGateResult fuseFromSamples(
            List<CplmNormalizedSample> samples,
            long windowStartMs,
            long windowEndMs,
            String windowKind,
            boolean hasStepTestEvidence,
            boolean hasPeerLinks) {
        return fuseFromSamples(samples, windowStartMs, windowEndMs, windowKind, hasStepTestEvidence, hasPeerLinks, null);
    }

    public static CplmGateResult fuseFromSamples(
            List<CplmNormalizedSample> samples,
            long windowStartMs,
            long windowEndMs,
            String windowKind,
            boolean hasStepTestEvidence,
            boolean hasPeerLinks,
            CplmLoopDynamicsProfile profileOrNull) {
        String loopId = samples == null || samples.isEmpty() ? "UNKNOWN" : samples.get(0).loopId;
        String loopType = null;
        String assetUuid = null;
        if (samples != null) {
            for (CplmNormalizedSample s : samples) {
                if (loopType == null && s.loopType != null && !s.loopType.trim().isEmpty()) loopType = s.loopType;
                if (assetUuid == null && s.assetUuid != null && !s.assetUuid.trim().isEmpty()) assetUuid = s.assetUuid;
            }
        }
        CplmLoopDynamicsProfile profile = profileOrNull != null
                ? profileOrNull
                : CplmDynamicsParameterSetSupport.resolveDefault(loopId, loopType, assetUuid);
        CplmShortFeatureResult shortF = CplmGateEngine.computeShortFeatures(
                samples, windowStartMs, windowEndMs, windowKind, profile);
        // P2-5: previously an EMPTY long result was substituted when short data
        // was insufficient, while the streaming path passes the real one - so
        // the same window carried different metrics depending on which job wrote
        // it, and the row with LESS data reported MORE. Compute the long
        // diagnostics unconditionally, exactly like streaming; fuse() handles
        // insufficiency itself and P1-10's long_metrics_qualified flags the
        // provenance either way.
        CplmLongDiagnosticsResult longD = CplmGateEngine.computeLongDiagnostics(
                samples, windowStartMs, windowEndMs, windowKind, profile);
        return fuse(shortF, longD, hasStepTestEvidence, hasPeerLinks, profile);
    }
}
