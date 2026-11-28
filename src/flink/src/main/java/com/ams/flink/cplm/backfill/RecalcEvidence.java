package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import com.ams.flink.cplm.evidence.EvidenceArtifact;
import com.ams.flink.cplm.evidence.EvidenceEmission;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.util.List;
import java.util.function.Consumer;

/**
 * CHG-232 (Task 3.2b): the boundary evidence sets of a recalculation - what the live Long and Fusion jobs put on the
 * evidence topic at a plant boundary, for the windows the run recalculates:
 * <ul>
 *   <li><b>Which marks:</b> a target mark ({@link RecalcPlan#emits}: from the first mark, a fused kind, inside a target
 *       range) that is a boundary for its kind - the live jobs' own decision, {@code EvidencePolicy.boundary}, from the
 *       live jobs' plant clock arguments ({@link RecalcPlan#evidencePolicy}: the plant day start for 24h, it and twelve
 *       hours later for 12h, CHG-102 5a / CHG-106). A warm-up mark, a non-target mark or a mark between boundaries emits
 *       none.</li>
 *   <li><b>Throttling:</b> the live throttle never holds a boundary set ({@code EvidenceThrottle.action} returns BOUNDARY
 *       before the policy and the interval are asked), so none is held here. The FINDING evidence the live jobs emit
 *       between boundaries is not reproduced: cplm-api archives boundary sets only.</li>
 *   <li><b>The set:</b> the Long tier's artifacts of the window's long result (as computed, with its intermediates),
 *       stamped at the mark, then the fusion tier's of its verdict (the G11 lanes, G13 when the long row had no analysis,
 *       G14, and the G15 decision record whose case_state tells cplm-api's archiver a complete set from an incomplete one),
 *       stamped at the window end - built, capped and stamped by {@link EvidenceEmission}, the live jobs' code.</li>
 *   <li><b>Lineage:</b> every artifact also carries provenance {@code purpose = BACKFILL} and the run's
 *       {@code analysis_run_id}: cplm-api files it beside a live artifact of the same evidence id and archives the set
 *       only when the official gate row of the window carries this run (sets without a run id are dropped).</li>
 * </ul>
 */
public final class RecalcEvidence {
    private static final ObjectMapper MAPPER = new ObjectMapper();

    private RecalcEvidence() {
    }

    /** Whether the verdict of {@code windowKind} at {@code markMs} takes its boundary set. */
    public static boolean due(RecalcPlan plan, String loopId, String windowKind, long markMs) {
        return plan.emits(loopId, windowKind, markMs) && plan.evidencePolicy.boundary(windowKind, markMs);
    }

    /**
     * The boundary set of one recalculated window, to {@code sink} record by record (per artifact its manifest, then its
     * chunks); returns how many records. Call it before the verdict is stamped for the gate-results topic.
     *
     * @param longResult the window's long result as {@code LongMarkCalculator} returned it (its intermediates kept)
     * @param fused      the verdict fused from it
     * @param markMs     the mark (= both windows' end)
     */
    public static int emit(RecalcPlan plan, CplmLongDiagnosticsResult longResult, CplmGateResult fused, long markMs,
                           Consumer<String> sink) {
        List<EvidenceArtifact> longTier = EvidenceEmission.longArtifacts(longResult, true, markMs, plan.evidencePolicy);
        List<EvidenceArtifact> fusionTier = EvidenceEmission.fusionArtifacts(fused, true, plan.evidencePolicy);
        lineage(longTier, plan.analysisRunId);
        lineage(fusionTier, plan.analysisRunId);
        return EvidenceEmission.emit(longTier, MAPPER, markMs, sink)
                + EvidenceEmission.emit(fusionTier, MAPPER, fused.windowEndMs, sink);
    }

    private static void lineage(List<EvidenceArtifact> artifacts, String analysisRunId) {
        for (EvidenceArtifact a : artifacts) {
            a.provenance.put("purpose", CplmBackfillRecalcJob.PURPOSE);
            a.provenance.put("analysis_run_id", analysisRunId);
        }
    }
}
