package com.ams.flink.cplm.health;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.List;

/**
 * v2.5 Task 1H.4: the effective-dated device bindings of one loop, as cplm-api broadcasts them
 * on traverse.cpa.ams.metadata.updates under the attribute {@code cplm.loop.binding}
 * ({@code {"calcInstanceId": loopId, "parameters": [{"name": "cplm.loop.binding", "value": "{...}"}]}}).
 * History resolves the device installed at a given time; no binding = NOT_CONFIGURED.
 *
 * <p>CHG-301 / CHG-305 (H2, O-6): cplm-api now projects the attribute from {@code cpm.instrument_link} (version 2):
 * every link with its kind, the cascade partner's PV transmitter and valve positioner as {@code PARTNER_PV} /
 * {@code PARTNER_VP} DEPENDENCY entries, and the loop's watch-only switch ({@code health_mode} + its timeline). A
 * version-1 value (the old binding table) parses as before: kind PRIMARY, no mode history (watch-only).
 */
public final class LoopBindings implements Serializable {
    private static final long serialVersionUID = 1L;
    public static final String ATTRIBUTE = "cplm.loop.binding";
    private static final ObjectMapper MAPPER = new ObjectMapper();

    public static final class Binding implements Serializable {
        private static final long serialVersionUID = 1L;
        public String bindingId = "";
        public String signalRole = "";
        public String deviceId = "";
        public String installationId;
        public String sourceId = "";
        public long validFromMs;
        public Long validToMs;
        /** PRIMARY | VALVE_POSITIONER | REDUNDANT | COMPENSATION | DEPENDENCY (version 1: PRIMARY). */
        public String kind = "PRIMARY";
        /** The cascade partner whose device this is (PARTNER_PV / PARTNER_VP), else null. */
        public String partnerLoopId;
        /** The device output this signal reads, when the link says (null = the whole device). */
        public String variableId;

        /**
         * The lane this binding feeds (the LOOP_CONTEXT role / context key): the signal role for the main device and the
         * positioner ({@code PV}, {@code VP}, {@code OP}; a positioner on OP is {@code OP#VALVE_POSITIONER#<device>}, one lane
         * per valve, so split-range valves are judged one by one),
         * {@code PARTNER_PV} / {@code PARTNER_VP} for a partner's device, {@code <role>#<kind>#<device>} for the others.
         */
        public String laneKey() {
            if (signalRole.startsWith("PARTNER_")) return signalRole;
            if ("PRIMARY".equals(kind)) return signalRole;
            if ("VALVE_POSITIONER".equals(kind)) return "OP".equals(signalRole) ? "OP#VALVE_POSITIONER#" + deviceId : signalRole;
            return signalRole + "#" + kind + "#" + deviceId;
        }

        public boolean coversAt(long atMs) {
            return validFromMs <= atMs && (validToMs == null || atMs < validToMs);
        }
    }

    public String loopId = "";
    public List<Binding> bindings = new ArrayList<>();
    /** CHG-304: WATCH | ENFORCE now, and the loop's mode timeline (ascending; before the first step = WATCH). */
    public String healthMode = HealthModes.WATCH;
    public List<HealthModes.Step> modeHistory = new ArrayList<>();

    /** Returns the loop id and bindings when the envelope carries the binding attribute, else null. */
    public static LoopBindings fromMetadataEnvelope(String json) {
        try {
            JsonNode root = MAPPER.readTree(json);
            String loopId = root.path("calcInstanceId").asText(null);
            if (loopId == null || !root.path("parameters").isArray()) return null;
            for (JsonNode p : root.path("parameters")) {
                if (!ATTRIBUTE.equals(p.path("name").asText())) continue;
                JsonNode value = MAPPER.readTree(p.path("value").asText("{}"));
                LoopBindings lb = new LoopBindings();
                lb.loopId = loopId;
                for (JsonNode b : value.path("bindings")) {
                    Binding x = new Binding();
                    x.bindingId = b.path("binding_id").asText("");
                    x.signalRole = b.path("signal_role").asText("").toUpperCase();
                    x.deviceId = b.path("device_id").asText("");
                    x.installationId = b.path("installation_id").asText(null);
                    x.sourceId = b.path("source_id").asText("");
                    x.validFromMs = b.path("valid_from_ms").asLong(0);
                    x.validToMs = b.path("valid_to_ms").isNull() || b.path("valid_to_ms").isMissingNode() ? null : b.path("valid_to_ms").asLong();
                    x.kind = b.path("kind").asText("PRIMARY").toUpperCase();
                    x.partnerLoopId = b.path("partner_loop_id").isTextual() ? b.path("partner_loop_id").asText() : null;
                    x.variableId = b.path("variable_id").isTextual() ? b.path("variable_id").asText() : null;
                    lb.bindings.add(x);
                }
                lb.healthMode = HealthModes.normalize(value.path("health_mode").asText(HealthModes.WATCH));
                lb.modeHistory = HealthModes.parse(value.path("health_mode_history"));
                return lb;
            }
            return null;
        } catch (Exception e) {
            return null;
        }
    }

    public String toJson() {
        try {
            return MAPPER.writeValueAsString(MAPPER.valueToTree(this));
        } catch (Exception e) {
            return "{}";
        }
    }

    public static LoopBindings fromStateJson(String json) {
        try {
            return MAPPER.treeToValue(MAPPER.readTree(json), LoopBindings.class);
        } catch (Exception e) {
            return null;
        }
    }

    /** The (loop, role, binding) triples that name this device at {@code atMs}. */
    public List<Binding> bindingsForDevice(String deviceId, long atMs) {
        List<Binding> out = new ArrayList<>();
        for (Binding b : bindings) if (b.deviceId.equals(deviceId) && b.coversAt(atMs)) out.add(b);
        return out;
    }
}
