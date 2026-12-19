package com.ams.flink.cplm.structure;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.List;

/**
 * SME review R02 fixes, workstream A (CHG-390..398): the JSON of the pair record's R02 fields - written after the
 * Phase 2-4 fields, each group only when the record has it (a record read from a jar before R02 round-trips unchanged).
 * New keys only; no existing key changes meaning, so the UI keeps reading the record as before.
 */
final class PairFindingsJson {

    private PairFindingsJson() {
    }

    static void write(PairAssessment a, ObjectNode o) {
        if (a.unmappedModes != null) strings(o, "unmapped_modes", a.unmappedModes);                       // H5
        if (a.speedEstimationMethod != null) {                                                            // M1
            o.put("speed_estimation_method", a.speedEstimationMethod);
            o.put("speed_evidence_authority", a.speedEvidenceAuthority);
            o.put("speed_model_quality", a.speedModelQuality);
            o.put("speed_threshold_policy", a.speedThresholdPolicy);
            o.put("speed_unavailable_reason", a.speedUnavailableReason);
        }
        if (a.followBasis != null) {                                                                      // M2
            o.put("follow_basis", a.followBasis);
            num(o, "follow_model_residual_share", a.followModelResidualShare);
        }
        if (a.hypotheses != null) {                                                                       // H1 / M3
            strings(o, "instrument_loop_ids", a.instrumentLoopIds == null ? new String[0] : a.instrumentLoopIds);
            o.put("independent_cause", a.independentCause);
            o.put("independent_cause_loop_id", a.independentCauseLoopId);
            o.put("independent_cause_reason", a.independentCauseReason);
            o.put("unresolved", a.unresolved);
            ArrayNode hs = o.putArray("hypotheses");
            for (PairHypothesis h : a.hypotheses) {
                ObjectNode x = hs.addObject();
                x.put("cause", h.cause);
                x.put("loop_id", h.loopId);
                x.put("status", h.status);
                strings(x, "supporting", h.supporting);
                strings(x, "contradicting", h.contradicting);
            }
            strings(o, "observations", a.observations == null ? new String[0] : a.observations);
            strings(o, "inhibited_checks", a.inhibitedChecks == null ? new String[0] : a.inhibitedChecks);
        }
        if (a.excludedReasons != null) {                                                                  // H9
            num(o, "eligible_duration_s", a.eligibleDurationS);
            o.put("eligible_segments", a.eligibleSegments);
            num(o, "dynamics_segment_s", a.dynamicsSegmentS);
            ObjectNode ex = o.putObject("excluded_durations_s");
            for (int k = 0; k < a.excludedReasons.length; k++) ex.put(a.excludedReasons[k], a.excludedDurationsS[k]);
        }
    }

    static void read(JsonNode n, PairAssessment a) {
        a.unmappedModes = strings(n.get("unmapped_modes"));
        if (n.path("speed_estimation_method").isTextual()) {
            a.speedEstimationMethod = n.path("speed_estimation_method").asText();
            a.speedEvidenceAuthority = text(n, "speed_evidence_authority");
            a.speedModelQuality = text(n, "speed_model_quality");
            a.speedThresholdPolicy = text(n, "speed_threshold_policy");
            a.speedUnavailableReason = text(n, "speed_unavailable_reason");
        }
        if (n.path("follow_basis").isTextual()) {
            a.followBasis = n.path("follow_basis").asText();
            JsonNode v = n.get("follow_model_residual_share");
            a.followModelResidualShare = v != null && v.isNumber() ? v.asDouble() : Double.NaN;
        }
        JsonNode hs = n.get("hypotheses");
        if (hs != null && hs.isArray()) {
            a.instrumentLoopIds = strings(n.get("instrument_loop_ids"));
            a.independentCause = text(n, "independent_cause");
            a.independentCauseLoopId = text(n, "independent_cause_loop_id");
            a.independentCauseReason = text(n, "independent_cause_reason");
            a.unresolved = n.path("unresolved").asBoolean(false);
            List<PairHypothesis> out = new ArrayList<>();
            for (JsonNode x : hs) {
                String[] sup = strings(x.get("supporting")), con = strings(x.get("contradicting"));
                out.add(PairHypothesis.of(text(x, "cause"), text(x, "loop_id"), text(x, "status"), sup == null ? new String[0] : sup,
                        con == null ? new String[0] : con));
            }
            a.hypotheses = out.toArray(new PairHypothesis[0]);
            a.observations = strings(n.get("observations"));
            a.inhibitedChecks = strings(n.get("inhibited_checks"));
        }
        JsonNode ex = n.get("excluded_durations_s");
        if (ex != null && ex.isObject()) {
            JsonNode e = n.get("eligible_duration_s");
            a.eligibleDurationS = e != null && e.isNumber() ? e.asDouble() : Double.NaN;
            a.eligibleSegments = n.path("eligible_segments").asInt(0);
            JsonNode d = n.get("dynamics_segment_s");
            a.dynamicsSegmentS = d != null && d.isNumber() ? d.asDouble() : Double.NaN;
            List<String> rs = new ArrayList<>();
            List<Double> ds = new ArrayList<>();
            ex.fields().forEachRemaining(f -> {
                rs.add(f.getKey());
                ds.add(f.getValue().asDouble());
            });
            a.excludedReasons = rs.toArray(new String[0]);
            a.excludedDurationsS = new double[ds.size()];
            for (int k = 0; k < ds.size(); k++) a.excludedDurationsS[k] = ds.get(k);
        }
    }

    private static void strings(ObjectNode o, String k, String[] v) {
        ArrayNode arr = o.putArray(k);
        for (String s : v) arr.add(s);
    }

    private static String[] strings(JsonNode v) {
        if (v == null || !v.isArray()) return null;
        String[] out = new String[v.size()];
        for (int i = 0; i < out.length; i++) out[i] = v.get(i).asText();
        return out;
    }

    private static void num(ObjectNode o, String k, double v) {
        if (Double.isFinite(v)) o.put(k, v); else o.putNull(k);
    }

    private static String text(JsonNode n, String k) {
        JsonNode v = n.get(k);
        return v == null || v.isNull() ? null : v.asText();
    }
}
