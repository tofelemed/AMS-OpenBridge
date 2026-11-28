package com.ams.flink.cplm.evidence;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.util.List;
import java.util.function.Consumer;

/**
 * CHG-232 (Task 3.2b): the pure part of the live Long and Fusion jobs' evidence emission, shared with the bounded
 * recalculation job:
 * <ul>
 *   <li>what one result's artifacts are - its tier's builder ({@link LongArtifacts}, capped at the policy's
 *       {@code maxCycles}; {@link FusionArtifacts});</li>
 *   <li>how they are stamped ({@link EmissionStamp}, CHG-102 5a: FINDING, or BOUNDARY with the plant boundary's kind,
 *       zone, local end and set id) at the result's clock - the Long timer's mark, the fused window's end;</li>
 *   <li>the evidence topic's records they become ({@link EvidenceKafkaRecords}: per artifact its manifest, then its
 *       chunks), handed over one by one, in that order.</li>
 * </ul>
 * Whether a result emits at all - the policy, the throttle and its state - stays in each live operator. A caller may add
 * provenance between the two steps: the recalculation stamps purpose and analysis_run_id there.
 */
public final class EvidenceEmission {
    private EvidenceEmission() {
    }

    /** The Long tier's artifacts of {@code r}, stamped at {@code nowMs} (the Long job's timer timestamp = the window end). */
    public static List<EvidenceArtifact> longArtifacts(CplmLongDiagnosticsResult r, boolean boundary, long nowMs, EvidencePolicy policy) {
        List<EvidenceArtifact> artifacts = LongArtifacts.artifacts(r, policy.maxCycles);
        EmissionStamp.stamp(artifacts, boundary, r.loopId, r.windowKind, nowMs, policy.plantClock);
        return artifacts;
    }

    /** The fusion tier's artifacts of {@code fused}, stamped at its window end (the fusion job's clock, never wall time). */
    public static List<EvidenceArtifact> fusionArtifacts(CplmGateResult fused, boolean boundary, EvidencePolicy policy) {
        List<EvidenceArtifact> artifacts = FusionArtifacts.artifacts(fused);
        EmissionStamp.stamp(artifacts, boundary, fused.loopId, fused.windowKind, fused.windowEndMs, policy.plantClock);
        return artifacts;
    }

    /** Hands each artifact's records (its manifest, then its chunks) to {@code sink}, emitted at {@code emittedAtMs}; returns how many. */
    public static int emit(List<EvidenceArtifact> artifacts, ObjectMapper mapper, long emittedAtMs, Consumer<String> sink) {
        int records = 0;
        for (EvidenceArtifact a : artifacts) {
            for (String record : EvidenceKafkaRecords.records(a, mapper, emittedAtMs)) {
                sink.accept(record);
                records++;
            }
        }
        return records;
    }
}
