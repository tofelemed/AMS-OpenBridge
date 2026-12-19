package com.ams.flink.cplm;

import java.util.ArrayList;
import java.util.List;

/**
 * One bounded window evaluated the way {@link CplmHistoricalReplayJob#computeWindow} always has, with the stage results
 * kept: source samples materialized on the window's median period, the profile resolved under the registry's parameter
 * set (plus the run's bundle when it carries one), short features + long diagnostics computed with that profile, fused,
 * and persistence applied with an empty history (a bounded run is a first-seen family, audit-jobs.md C-F1).
 *
 * <p>CHG-102 5c: the replay job's computeWindow and the on-demand evaluation job both go through here, so an evaluated
 * window carries the same method run ids as a replay of the same window; the evaluation also needs the short and long
 * stage results for their evidence artifacts.
 */
public final class WindowEvaluation {
    public final List<CplmNormalizedSample> evaluationSamples;
    public final CplmLoopDynamicsProfile profile;
    public final CplmShortFeatureResult shortFeatures;
    public final CplmLongDiagnosticsResult longDiagnostics;
    public final CplmGateResult fused;

    private WindowEvaluation(List<CplmNormalizedSample> evaluationSamples, CplmLoopDynamicsProfile profile,
                             CplmShortFeatureResult shortFeatures, CplmLongDiagnosticsResult longDiagnostics, CplmGateResult fused) {
        this.evaluationSamples = evaluationSamples;
        this.profile = profile;
        this.shortFeatures = shortFeatures;
        this.longDiagnostics = longDiagnostics;
        this.fused = fused;
    }

    public static WindowEvaluation evaluate(List<CplmNormalizedSample> samples, long windowStart, long windowEnd, String windowKind,
                                            boolean hasStepTest, boolean hasPeerLinks,
                                            CplmDynamicsParameterSetSupport.Lookup lookup,
                                            com.ams.flink.cplm.replay.BoundedBundle bundle) {
        return evaluate(samples, windowStart, windowEnd, windowKind, hasStepTest, hasPeerLinks, lookup, bundle, null);
    }

    /**
     * CHG-306 (H2.5): with the loop's health timeline ({@link com.ams.flink.cplm.health.HealthHistory}); null = none, the
     * window is fused exactly as before H2. Health applies only where the live fusion job applies it (switch ENFORCE at
     * the window end).
     */
    public static WindowEvaluation evaluate(List<CplmNormalizedSample> samples, long windowStart, long windowEnd, String windowKind,
                                            boolean hasStepTest, boolean hasPeerLinks,
                                            CplmDynamicsParameterSetSupport.Lookup lookup,
                                            com.ams.flink.cplm.replay.BoundedBundle bundle,
                                            com.ams.flink.cplm.health.HealthTimeline health) {
        return evaluate(samples, windowStart, windowEnd, windowKind, hasStepTest, hasPeerLinks, lookup, bundle, health, null);
    }

    /**
     * CHG-347 (loop types Phase 4, item 4.4): with the cascade context ({@link com.ams.flink.cplm.structure.PairContext}):
     * the samples carry the structure valid at their time (normal mode, role) and the window gets the pair record from the
     * loop's and the partner's samples, so the role rules and the one-problem-per-pair counting apply as live. Null = no
     * context: exactly as before.
     */
    public static WindowEvaluation evaluate(List<CplmNormalizedSample> samples, long windowStart, long windowEnd, String windowKind,
                                            boolean hasStepTest, boolean hasPeerLinks,
                                            CplmDynamicsParameterSetSupport.Lookup lookup,
                                            com.ams.flink.cplm.replay.BoundedBundle bundle,
                                            com.ams.flink.cplm.health.HealthTimeline health,
                                            com.ams.flink.cplm.structure.PairContext pair) {
        // audit-jobs.md C-F7: the window's own median inter-sample period, clamped, design default as fallback
        long periodMs = CplmHistoricalReplayJob.medianPeriodMs(samples, CplmHistoricalReplayJob.EVALUATION_PERIOD_MS);
        List<CplmNormalizedSample> evaluationSamples = CplmHistoricalReplayJob.materializeEvaluationSamples(
                samples, windowStart, windowEnd, periodMs);
        CplmNormalizedSample first = evaluationSamples.isEmpty() ? null : evaluationSamples.get(0);
        CplmLoopDynamicsProfile profile = CplmDynamicsParameterSetSupport.resolve(
                first == null ? null : first.loopId,
                first == null ? null : first.loopType,
                first == null ? null : first.assetUuid,
                lookup);
        if (bundle != null) profile = bundle.apply(profile);
        for (CplmNormalizedSample s : evaluationSamples) s.resolvedProfile = profile;
        if (pair != null && first != null) pair.stamp(first.loopId, evaluationSamples);     // CHG-347
        // exactly CplmGateFusionEngine.fuseFromSamples with a resolved profile: both stages computed unconditionally (P2-5)
        CplmShortFeatureResult shortF = CplmGateEngine.computeShortFeatures(
                evaluationSamples, windowStart, windowEnd, windowKind, profile);
        CplmLongDiagnosticsResult longD = CplmGateEngine.computeLongDiagnostics(
                evaluationSamples, windowStart, windowEnd, windowKind, profile);
        if (pair != null && first != null) {                                  // CHG-347: the pair record, as the Long job adds it
            longD.cascade = pair.evaluate(first.loopId, evaluationSamples, windowStart, windowEnd, windowKind, profile);
        }
        com.ams.flink.cplm.fusion.HealthLanes lanes = com.ams.flink.cplm.fusion.HealthFusion.choose(health, windowStart, windowEnd).applied;
        com.ams.flink.cplm.fusion.HealthVerdict.applyToPair(longD.cascade, lanes, longD.loopId, windowStart, windowEnd);
        CplmNormalizedSample newest = evaluationSamples.isEmpty() ? null : evaluationSamples.get(evaluationSamples.size() - 1);
        // CHG-399: a standalone declared loop has no structure context here: its declaration is read from the registry, as live
        longD.notSupported = com.ams.flink.cplm.structure.SupportScope.reasons(newest == null ? null : newest.loopStructure,
                pair != null, first == null ? null : first.loopId, lookup);
        CplmGateResult result = CplmGateFusionEngine.fuse(shortF, longD, hasStepTest, hasPeerLinks, profile, null, lanes);
        com.ams.flink.cplm.structure.SupportScope.apply(result, longD.notSupported);   // CHG-415, as FusionStep
        CplmGateFusionEngine.applyPersistence(result, new ArrayList<>(), profile);
        com.ams.flink.cplm.structure.PairAttribution.apply(result);          // CHG-270: one problem per pair
        return new WindowEvaluation(evaluationSamples, profile, shortF, longD, result);
    }
}
