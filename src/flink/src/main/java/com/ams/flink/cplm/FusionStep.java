package com.ams.flink.cplm;

import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.fusion.Recommendations;

import java.util.ArrayList;
import java.util.List;

/**
 * CHG-232: the Gate Fusion job's step for one long result - fuse it with its aligned short slice, apply temporal
 * persistence against the family history, and give the next history - as one pure function, so the live job
 * ({@code CplmGateFusionStreamJob.GateFusionProcess.processElement1}) and the bounded recalculation job run exactly the
 * same code. Reading and writing the state (open conditions, health contexts, the history) stays with the caller.
 */
public final class FusionStep {

    private FusionStep() {
    }

    /** The fused verdict and the family history to keep for its window kind (a record, written for Java 11). */
    public static final class Outcome {
        private final CplmGateResult result;
        private final List<String> nextFamilies;

        public Outcome(CplmGateResult result, List<String> nextFamilies) {
            this.result = result;
            this.nextFamilies = nextFamilies;
        }

        public CplmGateResult result() {
            return result;
        }

        public List<String> nextFamilies() {
            return nextFamilies;
        }
    }

    /**
     * The profile the live job fuses with: the one the long result carries (the parameter-set broadcast), else the
     * default for its loop id, loop type and asset.
     */
    public static CplmLoopDynamicsProfile profileFor(CplmLongDiagnosticsResult longD) {
        if (longD.resolvedProfile != null) return longD.resolvedProfile;
        CplmShortFeatureResult shortF = shortOf(longD);
        return CplmDynamicsParameterSetSupport.resolveDefault(longD.loopId,
                firstNonEmpty(longD.loopType, shortF.loopType), firstNonEmpty(longD.assetUuid, shortF.assetUuid));
    }

    /**
     * Fuses {@code longD} and applies persistence against {@code priorFamilies} (this kind only; null = none; never
     * changed). The next history adds the family as classified BEFORE the persistence cap - the capped confidence would stop
     * a new family from ever reaching its second agreeing window - with the window's interval, and keeps the entries of the
     * look-back (CHG-457: 96 h; PersistenceHistory). A window that could not be judged leaves no entry: no vote.
     *
     * @param profile the profile to apply; null = {@link #profileFor} (the live job passes that)
     */
    public static Outcome apply(CplmLongDiagnosticsResult longD, List<String> priorFamilies, OpenConditions open,
                                HealthLanes health, CplmLoopDynamicsProfile profile) {
        CplmLoopDynamicsProfile p = profile != null ? profile : profileFor(longD);
        CplmShortFeatureResult shortF = shortOf(longD);
        boolean hasStep = longD.observabilityFlags != null
                && !longD.observabilityFlags.contains("NO_STEP_TEST")
                && longD.observabilityFlags.contains("HAS_STEP_TEST");
        boolean hasPeer = longD.observabilityFlags != null
                && longD.observabilityFlags.contains("HAS_PEER_LINKS");

        // CHG-303: cascade cause rule 1 from the device states (a no-op unless health is enforced for this loop)
        com.ams.flink.cplm.fusion.HealthVerdict.applyToPair(longD.cascade, health, longD.loopId, longD.windowStartMs, longD.windowEndMs);
        // R02 H2 (CHG-400): a failed positioner makes a split / override valve finding a position-feedback fault (enforced lanes only)
        if (health != null && health.windowed && longD.structure != null) {
            com.ams.flink.cplm.structure.TypeAttribution.applyHealth(longD.structure,
                    com.ams.flink.cplm.health.HealthEffects.pairInput(health, longD.loopId), longD.loopId, longD.windowStartMs, longD.windowEndMs);
        }
        CplmGateResult fused = CplmGateFusionEngine.fuse(shortF, longD, hasStep, hasPeer, p, open, health);
        // CHG-415 (R02 13 / 18, item L5): a declared voted / median / compensated PV, batch recipe or multi-stage cascade -
        // its dependent checks NOT_SUPPORTED, no verdict; before the history vote and the pair attribution (a no-op otherwise)
        com.ams.flink.cplm.structure.SupportScope.apply(fused, longD.notSupported);
        String elevatedFamily = elevatedFamilyForHistory(fused);

        List<String> prior = priorFamilies != null ? priorFamilies : new ArrayList<>();
        CplmGateFusionEngine.applyPersistence(fused, prior, p);
        com.ams.flink.cplm.structure.PairAttribution.apply(fused);           // CHG-270: one problem per pair
        com.ams.flink.cplm.structure.TypeAttribution.apply(fused);           // CHG-364: split range, the valve named

        // CHG-421 (R02 15.1 / 15.5): one entry per judged window with its interval, kept for the look-back; a re-fired window
        // replaces its own entry, so duplicates and checkpoint replays add no vote
        List<String> next = com.ams.flink.cplm.fusion.PersistenceHistory.next(prior, elevatedFamily,
                fused.windowStartMs, fused.windowEndMs, Math.max(3, p.persistenceWindows));
        return new Outcome(fused, next);
    }

    /**
     * The vote the history records for {@code result}: its selected family when banded, else CLEAR; null = no vote, because
     * the window could not be judged (CHG-457: missing data, manual, out of service, not supported - {@code EXCLUDED_*} and
     * INSUFFICIENT_DATA - or a valve at its limit). Until then such a window counted as "nothing found", so a data gap held every finding back.
     */
    static String elevatedFamilyForHistory(CplmGateResult result) {
        if (result == null) return null;
        String d = result.diagnosis;
        if (d == null || d.startsWith("EXCLUDED_") || "INSUFFICIENT_DATA".equals(d)) return null;
        if (result.selectedFamily == null || "NONE".equalsIgnoreCase(result.selectedFamily)) {
            if (result.observabilityFlags.contains("AT_LIMIT")) return null;                   // not judged at the limit
            return com.ams.flink.cplm.fusion.PersistenceHistory.CLEAR;
        }
        // any banded call counts (CHG-094: G15 now names DETECTED / CLASSIFIED too, where it said SUSPECTED before)
        return Recommendations.bandOf(result.gate15Status) != null
                ? result.selectedFamily
                : com.ams.flink.cplm.fusion.PersistenceHistory.CLEAR;
    }

    /**
     * The long result's aligned short slice. No current producer emits a long record without one; if one ever does,
     * it is fused as insufficient rather than dropped.
     */
    private static CplmShortFeatureResult shortOf(CplmLongDiagnosticsResult longD) {
        if (longD.alignedShort != null) return longD.alignedShort;
        CplmShortFeatureResult shortF = new CplmShortFeatureResult();
        shortF.loopId = longD.loopId;
        shortF.assetUuid = longD.assetUuid;
        shortF.loopType = longD.loopType;
        shortF.windowKind = longD.windowKind;
        shortF.windowStartMs = longD.windowStartMs;
        shortF.windowEndMs = longD.windowEndMs;
        shortF.sufficientData = false;
        return shortF;
    }

    private static String firstNonEmpty(String a, String b) {
        if (a != null && !a.trim().isEmpty()) return a;
        if (b != null && !b.trim().isEmpty()) return b;
        return null;
    }
}
