package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;

import java.util.ArrayList;

/**
 * The fused verdict's family bookkeeping - the disqualifier list and the no-family outcome. Moved verbatim out of
 * CplmGateFusionEngine for CHG-270 (loop types Phase 2) to keep that file under the 500-line rule; no rule changed.
 */
public final class FamilyOutcome {
    private FamilyOutcome() {
    }

    public static void recordDisqualifiers(CplmGateResult result, FusionEvidence ev, CplmLoopDynamicsProfile profile) {
        result.familyDisqualifiers = result.familyDisqualifiers == null ? new ArrayList<>() : result.familyDisqualifiers;
        if (!ev.stictionQualified) result.familyDisqualifiers.add("stiction:FAMILY_DISQUALIFIED");
        if (!ev.oscillationQualified) result.familyDisqualifiers.add("oscillation:FAMILY_DISQUALIFIED");
        if (!ev.effortQualified) result.familyDisqualifiers.add("effort:FAMILY_DISQUALIFIED");
        if (!ev.geometrySelectable) {
            if (ev.geometryEvidenceOk && profile.isGeometryDecisiveForbidden() && !ev.geometryPrereqsMet) {
                result.familyDisqualifiers.add("geometry:GEOMETRY_ALONE_FORBIDDEN");
            } else {
                String joined = ev.geometryReasons.isEmpty() ? "FAMILY_DISQUALIFIED" : String.join(",", ev.geometryReasons);
                result.familyDisqualifiers.add("geometry:" + joined);
            }
        }
    }

    /** No family qualified (or the only one is forbidden): INSUFFICIENT_EVIDENCE, G14 not applicable. */
    public static void noFamily(CplmGateResult result, FusionVerdictV2 v2, Confirmation conf, boolean vpGap) {
        result.selectedFamily = "NONE";
        result.familyScore = 0;
        result.confidence = 0;
        result.diagnosis = "INSUFFICIENT_EVIDENCE";
        result.gate15Status = "INSUFFICIENT_EVIDENCE";
        result.severity = "LOW";
        result.gate14Status = "NOT_APPLICABLE";
        v2.confirmation = conf.notApplicable();
        result.insufficientEvidenceReason = DiagnosisBands.insufficientEvidenceReason(result, !vpGap);   // CHG-088
    }

}
