package com.ams.flink.cplm.health;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.List;

/**
 * v2.5 Task 1H.5: one LOOP_CONTEXT record of {@code traverse.cpa.context.instrument-health.v1}
 * as read by a consumer (the fusion job). The writer is {@link LoopHealthContext}; this is the
 * parsed mirror image - the eligibility Flink decided for one loop signal under the device bound
 * to it, plus the device interval it rests on (null when the role is NOT_CONFIGURED).
 * Flink POJO (public fields, no-arg constructor) so it can live in keyed state.
 */
public final class LoopHealthContextRecord implements Serializable {
    private static final long serialVersionUID = 1L;
    private static final ObjectMapper MAPPER = new ObjectMapper();

    public String loopId = "";
    public String role = "";
    public String deviceId = "";
    public String bindingId = "";
    public String eligibility = "UNKNOWN";
    public String descriptiveEligibility = "UNKNOWN";
    public String reason = "";
    public boolean hasInterval;
    public long fromMs;
    /** null = open. */
    public Long toMs;
    public List<String> activeFlags = new ArrayList<>();
    public String collectionState = "UNKNOWN";
    public String measurementImpact = "UNKNOWN";
    public String healthStateId = "";
    public int revision;
    public long emittedAtMs;
    /**
     * CHG-301 / CHG-304 (H2): set by the H2 context job, absent (null) on a record written before H2 - such a record is
     * read exactly as before (the newest per role, applied). WATCH | ENFORCE now; the loop's mode timeline (JSON).
     */
    public String healthMode;
    public String modeHistoryJson = "";
    public String signalRole = "";
    public String linkKind = "";
    public String partnerLoopId;
    public boolean noComm;
    /** CHG-413: every condition on the signal, worst first (H2 records after R02; empty before). */
    public List<String> conditions = new ArrayList<>();
    /** CHG-411: the interval's diagnostics as written by the source ("code (category): text"), never only the letter. */
    public List<String> diagnostics = new ArrayList<>();
    /** CHG-412: CHANGE_ONLY | OBSERVATION_AGE | NOT_REPORTED ("" before R02). */
    public String freshnessBasis = "";

    public LoopHealthContextRecord() {}

    /** Parses a context-topic record; returns null for anything that is not a LOOP_CONTEXT for a loop. */
    public static LoopHealthContextRecord fromJson(String json) {
        if (json == null || json.isEmpty()) return null;
        try {
            JsonNode n = MAPPER.readTree(json);
            if (n == null || !n.isObject()) return null;
            if (!LoopHealthContext.LOOP_CONTEXT.equals(n.path("record_kind").asText(""))) return null;
            LoopHealthContextRecord r = new LoopHealthContextRecord();
            r.loopId = n.path("loop_id").asText("");
            r.role = n.path("role").asText("");
            if (r.loopId.isEmpty() || r.role.isEmpty()) return null;
            r.deviceId = n.path("device_id").asText("");
            r.bindingId = n.path("binding_id").asText("");
            r.eligibility = n.path("eligibility").asText("UNKNOWN");
            r.descriptiveEligibility = n.path("descriptive_eligibility").asText("UNKNOWN");
            r.reason = n.path("reason").asText("");
            r.emittedAtMs = n.path("emitted_at_ms").asLong(0L);
            if (n.hasNonNull("health_mode")) {
                r.healthMode = HealthModes.normalize(n.path("health_mode").asText());
                r.modeHistoryJson = n.path("health_mode_history").asText("");
                r.signalRole = n.path("signal_role").asText("");
                r.linkKind = n.path("link_kind").asText("");
                r.partnerLoopId = n.path("partner_loop_id").isTextual() ? n.path("partner_loop_id").asText() : null;
                r.noComm = n.path("no_comm").asBoolean(false);
                for (JsonNode c : n.path("conditions")) r.conditions.add(c.asText());
                r.freshnessBasis = n.path("freshness_basis").asText("");
            }
            JsonNode i = n.get("interval");
            if (i != null && i.isObject()) {
                r.hasInterval = true;
                r.fromMs = i.path("from_ms").asLong(0L);
                JsonNode to = i.get("to_ms");
                r.toMs = to != null && to.isNumber() ? to.asLong() : null;
                JsonNode flags = i.get("active_flags");
                if (flags != null && flags.isArray()) for (JsonNode f : flags) r.activeFlags.add(f.asText());
                r.collectionState = i.path("collection_state").asText("UNKNOWN");
                r.measurementImpact = i.path("measurement_impact").asText("UNKNOWN");
                r.healthStateId = i.path("health_state_id").asText("");
                r.revision = i.path("revision").asInt(0);
                for (JsonNode d : i.path("diagnostics")) {
                    String text = new HealthInterval.DiagnosticFlags().withText(d.path("native_code").asText(""),
                            d.path("native_category").asText(""), d.path("message").asText("")).describe();
                    if (!text.isEmpty()) r.diagnostics.add(text);
                }
            }
            return r;
        } catch (Exception e) {
            return null;
        }
    }

    /** Written by the H2 context job (carries the switch); false for a record written before H2. */
    public boolean isH2() { return healthMode != null; }

    public boolean isIneligible() { return "INELIGIBLE".equals(eligibility); }
    public boolean isLimited() { return "LIMITED".equals(eligibility); }
    public boolean isNotConfigured() { return "NOT_CONFIGURED".equals(eligibility); }
}
