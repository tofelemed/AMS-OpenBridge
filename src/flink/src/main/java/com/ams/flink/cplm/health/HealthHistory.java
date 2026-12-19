package com.ams.flink.cplm.health;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * CHG-306 (H2.5): a loop's health timeline for a BOUNDED job (backfill recalculation, replay, on-demand evaluation,
 * evidence rebuild), built the way the live context job builds it: the loop's {@code cplm.loop.binding} attribute (from
 * the registry records the job's driver already reads) joined with the device intervals the context job published
 * ({@code DEVICE_INTERVAL} records of the compacted instrument-health context topic, which keeps one record per
 * interval and revision), every interval clipped to its binding by the same {@link LoopHealthContext#lane} code. The
 * watch-only switch comes with the binding, so a recalculated window is judged with health exactly when the live one
 * was (mode at the window end).
 */
public final class HealthHistory {
    private static final ObjectMapper MAPPER = new ObjectMapper();

    private HealthHistory() {
    }

    /** device id -> its intervals (latest record per from/revision), from DEVICE_INTERVAL records; other records skipped. */
    public static Map<String, List<HealthInterval>> devices(List<String> contextRecords) {
        Map<String, Map<String, HealthInterval>> byDevice = new LinkedHashMap<>();
        if (contextRecords != null) {
            for (String json : contextRecords) {
                HealthInterval i = deviceInterval(json);
                if (i == null) continue;
                byDevice.computeIfAbsent(i.deviceId, k -> new LinkedHashMap<>()).put(i.fromMs + "|" + i.revision, i);
            }
        }
        Map<String, List<HealthInterval>> out = new LinkedHashMap<>();
        for (Map.Entry<String, Map<String, HealthInterval>> e : byDevice.entrySet()) out.put(e.getKey(), new ArrayList<>(e.getValue().values()));
        return out;
    }

    /** The loop's timeline; null when the loop has no H2 binding attribute (then the bounded path fuses as before H2). */
    public static HealthTimeline timeline(String loopId, CplmDynamicsParameterSetSupport.Lookup lookup,
                                          Map<String, List<HealthInterval>> devices) {
        if (lookup == null || loopId == null) return null;
        String value = lookup.get(loopId + ":" + LoopBindings.ATTRIBUTE);
        if (value == null || value.isEmpty()) return null;
        String envelope;
        try {
            envelope = MAPPER.createObjectNode().put("calcInstanceId", loopId)
                    .set("parameters", MAPPER.createArrayNode().add(MAPPER.createObjectNode()
                            .put("name", LoopBindings.ATTRIBUTE).put("value", value))).toString();
        } catch (RuntimeException e) {
            return null;
        }
        LoopBindings lb = LoopBindings.fromMetadataEnvelope(envelope);
        return lb == null ? null : timeline(lb, devices);
    }

    /** The lanes of {@code lb} over all of {@code devices}' intervals, as the context job would have rendered them. */
    public static HealthTimeline timeline(LoopBindings lb, Map<String, List<HealthInterval>> devices) {
        List<LoopHealthContextRecord> records = new ArrayList<>();
        if (lb.bindings.isEmpty()) {
            records.add(LoopHealthContextRecord.fromJson(LoopHealthContext.notConfigured(MAPPER, lb, "PV", 0L)));
        }
        for (LoopBindings.Binding b : lb.bindings) {
            // the base layer: linked, not reported (any device interval starting at or after it wins)
            add(records, LoopHealthContext.lane(MAPPER, lb, b, null, "HISTORY", 0L));
            List<HealthInterval> intervals = devices == null ? null : devices.get(b.deviceId);
            if (intervals == null) continue;
            for (HealthInterval i : intervals) add(records, LoopHealthContext.lane(MAPPER, lb, b, i, "HISTORY", i.fromMs + 1));
        }
        return HealthTimeline.of(records);
    }

    private static void add(List<LoopHealthContextRecord> records, String json) {
        if (json == null) return;
        LoopHealthContextRecord r = LoopHealthContextRecord.fromJson(json);
        if (r != null) records.add(r);
    }

    /** One DEVICE_INTERVAL record of the context topic as an interval (null for anything else). */
    static HealthInterval deviceInterval(String json) {
        if (json == null || !json.contains(LoopHealthContext.DEVICE_INTERVAL)) return null;
        try {
            JsonNode n = MAPPER.readTree(json);
            if (!LoopHealthContext.DEVICE_INTERVAL.equals(n.path("record_kind").asText())) return null;
            JsonNode i = n.path("interval");
            if (!i.isObject()) return null;
            HealthInterval h = new HealthInterval();
            h.tenantId = i.path("tenant_id").asText("");
            h.site = i.path("site").asText("");
            h.deviceId = i.path("device_id").asText("");
            h.fromMs = i.path("from_ms").asLong(0);
            h.toMs = i.path("to_ms").isNumber() ? i.path("to_ms").asLong() : null;
            h.boundaryKind = i.path("boundary_kind").asText("OPEN");
            for (JsonNode f : i.path("active_flags")) h.activeFlags.add(f.asText());
            h.nativeStatus = i.path("native_status").asText("");
            h.collectionState = i.path("collection_state").asText("UNKNOWN");
            h.measurementImpact = i.path("measurement_impact").asText("UNKNOWN");
            h.healthStateId = i.path("health_state_id").asText("");
            for (JsonNode v : i.path("affected_variable_ids")) h.affectedVariableIds.add(v.asText());
            for (JsonNode v : i.path("diagnostic_ids")) h.diagnosticIds.add(v.asText());
            h.fromObservationId = i.path("from_observation_id").asText("");
            h.stateComplete = i.path("state_complete").asBoolean(false);
            h.verifiedAtMs = i.path("verified_at_ms").asLong(0);
            h.producerEpoch = i.path("producer_epoch").asLong(0);
            h.revision = i.path("revision").asInt(1);
            for (JsonNode d : i.path("diagnostics")) {
                List<String> flags = new ArrayList<>(), affected = new ArrayList<>();
                for (JsonNode f : d.path("flags")) flags.add(f.asText());
                for (JsonNode v : d.path("affected_variable_ids")) affected.add(v.asText());
                h.diagnostics.add(new HealthInterval.DiagnosticFlags(flags, affected, d.path("measurement_impact").asText("UNKNOWN"))
                        .withText(d.path("native_code").asText(""), d.path("native_category").asText(""), d.path("message").asText("")));
            }
            h.noComm = i.path("no_comm").asBoolean(false);
            h.noCommSinceMs = i.path("no_comm_since_ms").isNumber() ? i.path("no_comm_since_ms").asLong() : null;
            h.changeOnly = i.path("change_only").asBoolean(false);
            h.producerId = i.path("producer_id").asText("");
            h.observedAtMs = i.path("observed_at_ms").asLong(0);              // CHG-412
            h.receivedAtMs = i.path("received_at_ms").asLong(0);
            h.sourceId = i.path("source_id").asText("");
            h.mappingVersion = i.path("mapping_version").asText("");
            return h.deviceId.isEmpty() ? null : h;
        } catch (Exception e) {
            return null;
        }
    }
}
