package com.ams.flink.cplm.health;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;

/** Loop types H2 test fixtures: PRM observations, device intervals, version-2 bindings and the lanes the context job renders. */
public final class H2Fixtures {
    public static final ObjectMapper M = new ObjectMapper();
    public static final long T0 = 1_766_000_000_000L;
    public static final long MIN = 60_000L;
    public static final long HOUR = 3_600_000L;
    public static final String LOOP = "FIC10401";
    public static final String MASTER = "TIC10403";

    private H2Fixtures() {}

    /** A PRM adapter record: a complete snapshot (a real state) or, with {@code state} null, the comm-loss mark (code 30). */
    public static HealthObservation prm(String device, long observedMs, long seq, String state) {
        HealthObservation o = new HealthObservation();
        o.tenantId = "default"; o.site = "hdpe"; o.sourceId = "prm"; o.deviceId = device;
        o.messageKind = "STATE_SNAPSHOT"; o.observationId = "prm-" + device + "-" + seq;
        o.producerId = DeviceStateMachine.PRM_PRODUCER; o.producerEpoch = 1; o.sequence = seq;
        o.observedAtMs = observedMs; o.verifiedAtMs = observedMs; o.publishedAtMs = observedMs; o.receivedAtMs = observedMs;
        o.scanIntervalS = 86_400;
        boolean commLoss = state == null;
        o.stateComplete = !commLoss;
        o.collectionState = commLoss ? "OFFLINE" : "VERIFIED";
        o.measurementImpact = commLoss ? "UNKNOWN" : impact(state);
        if (!commLoss && !"OK".equals(state)) {
            o.activeFlags = new ArrayList<>(Collections.singletonList(state));
            HealthObservation.Diagnostic d = new HealthObservation.Diagnostic();
            d.diagnosticId = o.observationId; d.nativeCode = "x"; d.flags = new ArrayList<>(Collections.singletonList(state));
            d.measurementImpact = impact(state);
            o.diagnostics.add(d);
        }
        return o;
    }

    static String impact(String state) {
        switch (state) {
            case "F": return "INVALID";
            case "C": case "S": return "DEGRADED";
            default: return "VALID";
        }
    }

    /** A device interval as the state machine builds it from one PRM state. */
    public static HealthInterval interval(String device, String state, long fromMs, Long toMs) {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(prm(device, fromMs, 1, state), fromMs + 1000);
        HealthInterval i = m.current().copy();
        i.toMs = toMs;
        if (toMs != null) i.boundaryKind = "NEWER_STATE";
        return i;
    }

    /** One binding of a version-2 binding value. */
    public static ObjectNode binding(String id, String role, String kind, String device, long fromMs, Long toMs, String partner) {
        ObjectNode b = M.createObjectNode();
        b.put("binding_id", id); b.put("signal_role", role); b.put("kind", kind); b.put("device_id", device);
        b.putNull("installation_id"); b.put("source_id", "prm");
        b.put("valid_from_ms", fromMs);
        if (toMs == null) b.putNull("valid_to_ms"); else b.put("valid_to_ms", toMs);
        if (partner == null) b.putNull("partner_loop_id"); else b.put("partner_loop_id", partner);
        b.putNull("variable_id");
        return b;
    }

    /** The binding value cplm-api publishes (contract v2), with a mode timeline of (mode, fromMs) pairs. */
    public static LoopBindings bindings(String loopId, List<ObjectNode> bs, Object... modeSteps) {
        ObjectNode v = M.createObjectNode();
        v.put("loop_id", loopId); v.put("version", 2); v.put("source", "instrument_link"); v.put("unit", "U1");
        ArrayNode h = v.putArray("health_mode_history");
        String now = HealthModes.WATCH;
        for (int i = 0; i + 1 < modeSteps.length; i += 2) {
            now = (String) modeSteps[i];
            h.addObject().put("mode", now).put("from_ms", ((Number) modeSteps[i + 1]).longValue());
        }
        v.put("health_mode", now);
        ArrayNode a = v.putArray("bindings");
        for (ObjectNode b : bs) a.add(b);
        ObjectNode env = M.createObjectNode();
        env.put("calcInstanceId", loopId);
        env.putArray("parameters").addObject().put("name", LoopBindings.ATTRIBUTE).put("value", v.toString());
        return LoopBindings.fromMetadataEnvelope(env.toString());
    }

    /** The lane record the context job publishes for {@code b} under {@code device}'s interval (null = device never reported). */
    public static LoopHealthContextRecord lane(LoopBindings lb, int bindingIndex, HealthInterval device, long emittedAtMs) {
        String json = LoopHealthContext.lane(M, lb, lb.bindings.get(bindingIndex), device, "OPEN", emittedAtMs);
        return json == null ? null : LoopHealthContextRecord.fromJson(json);
    }

    public static List<LoopHealthContextRecord> list(LoopHealthContextRecord... rs) {
        List<LoopHealthContextRecord> out = new ArrayList<>();
        for (LoopHealthContextRecord r : rs) if (r != null) out.add(r);
        return out;
    }

    public static List<ObjectNode> of(ObjectNode... bs) {
        return Arrays.asList(bs);
    }
}
