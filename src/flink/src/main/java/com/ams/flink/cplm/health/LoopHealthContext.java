package com.ams.flink.cplm.health;

import com.ams.flink.cplm.identity.BuildIdentity;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

/**
 * v2.5 Task 1H.4: the records CplmInstrumentContextJob publishes on
 * traverse.cpa.context.instrument-health.v1 (compacted by {@code context_key}):
 * <ul>
 *   <li>DEVICE_INTERVAL - one device status interval (open, closed or a revision); key
 *       {@code device:<tenant>|<site>|<device>:<from_ms>:<revision>}, so every interval survives compaction.</li>
 *   <li>LOOP_CONTEXT - the eligibility of one loop signal under the device bound to it as of the
 *       interval; key {@code loop:<loop_id>:<role>}, so the latest context per signal survives.</li>
 * </ul>
 */
public final class LoopHealthContext {
    public static final String KEY_FIELD = "context_key";
    public static final String DEVICE_INTERVAL = "DEVICE_INTERVAL";
    public static final String LOOP_CONTEXT = "LOOP_CONTEXT";

    private LoopHealthContext() {
    }

    public static String deviceInterval(ObjectMapper m, HealthInterval i, String transitionKind, long emittedAtMs) {
        ObjectNode n = m.createObjectNode();
        n.put("record_kind", DEVICE_INTERVAL);
        n.put(KEY_FIELD, "device:" + i.tenantId + "|" + i.site + "|" + i.deviceId + ":" + i.fromMs + ":" + i.revision);
        n.put("transition", transitionKind);
        n.set("interval", i.toJson(m));
        stamp(n, emittedAtMs);
        return n.toString();
    }

    public static String loopContext(ObjectMapper m, String loopId, String role, String bindingId, HealthInterval i,
                                     HealthEligibilityPolicy.Result r, String transitionKind, long emittedAtMs) {
        return loopContextNode(m, loopId, role, bindingId, i, r, transitionKind, emittedAtMs).toString();
    }

    private static ObjectNode loopContextNode(ObjectMapper m, String loopId, String role, String bindingId, HealthInterval i,
                                              HealthEligibilityPolicy.Result r, String transitionKind, long emittedAtMs) {
        ObjectNode n = m.createObjectNode();
        n.put("record_kind", LOOP_CONTEXT);
        n.put(KEY_FIELD, "loop:" + loopId + ":" + role);
        n.put("loop_id", loopId);
        n.put("role", role);
        n.put("signal_id", loopId + "." + role);
        n.put("binding_id", bindingId == null ? "" : bindingId);
        n.put("device_id", i.deviceId);
        n.put("transition", transitionKind);
        n.put("eligibility", r.eligibility);
        n.put("descriptive_eligibility", r.descriptive);
        n.put("reason", r.reason);
        n.set("interval", i.toJson(m));
        stamp(n, emittedAtMs);
        return n;
    }

    /**
     * CHG-301 (H2): one lane of a version-2 binding - the device's interval CLIPPED to the binding's validity (a replaced
     * device's state ends where its link ends: fault 4), or, when the device never reported, a NOT_CHECKED interval over
     * the binding's validity (never healthy). The record carries the binding's kind, signal role, partner and the loop's
     * watch-only switch, so the fusion job knows what the lane is and whether it may change a result. Null when the
     * device interval and the binding do not overlap.
     *
     * @param device the device's interval, or null when the device has no state (never reported)
     */
    public static String lane(ObjectMapper m, LoopBindings lb, LoopBindings.Binding b, HealthInterval device,
                              String transitionKind, long emittedAtMs) {
        HealthInterval clipped = device == null ? notChecked(b) : clip(device, b);
        if (clipped == null) return null;
        HealthEligibilityPolicy.Result r = device == null
                ? new HealthEligibilityPolicy.Result("UNKNOWN", "UNKNOWN", "DEVICE_NOT_REPORTED")
                : HealthEligibilityPolicy.evaluate(clipped, signalIdOf(lb, b), b.variableId);
        ObjectNode n = loopContextNode(m, lb.loopId, b.laneKey(), b.bindingId, clipped, r, transitionKind, emittedAtMs);
        n.put("signal_role", b.signalRole);
        n.put("link_kind", b.kind);
        if (b.partnerLoopId == null) n.putNull("partner_loop_id"); else n.put("partner_loop_id", b.partnerLoopId);
        n.put("no_comm", clipped.noComm);
        // CHG-413: every condition on the signal (the worst is "reason"); CHG-412: how freshness is known
        org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode cs = n.putArray("conditions");
        for (String c : r.conditions) cs.add(c);
        n.put("freshness_basis", freshnessBasis(clipped, device != null));
        n.put("health_mode", lb.healthMode);
        n.put("health_mode_history", HealthModes.toJson(lb.modeHistory));
        return n.toString();
    }

    /**
     * CHG-412 (R02 14, D12 pending): how the lane's freshness is known. CHANGE_ONLY = the source sends changes only and no
     * heartbeat (PRM): the last real state holds, its freshness is NOT verified (never "fresh", never STALE by age);
     * OBSERVATION_AGE = judged from the last successful observation (a heartbeat source); NOT_REPORTED = no state yet.
     */
    public static final String FRESHNESS_CHANGE_ONLY = "CHANGE_ONLY";
    public static final String FRESHNESS_OBSERVATION_AGE = "OBSERVATION_AGE";
    public static final String FRESHNESS_NOT_REPORTED = "NOT_REPORTED";

    static String freshnessBasis(HealthInterval i, boolean reported) {
        if (!reported) return FRESHNESS_NOT_REPORTED;
        return i.changeOnly ? FRESHNESS_CHANGE_ONLY : FRESHNESS_OBSERVATION_AGE;
    }

    /** The signal id the policy matches variables against: the partner's signal for a partner lane. */
    static String signalIdOf(LoopBindings lb, LoopBindings.Binding b) {
        if (b.partnerLoopId != null && b.signalRole.startsWith("PARTNER_")) return b.partnerLoopId + "." + b.signalRole.substring(8);
        return lb.loopId + "." + b.signalRole;
    }

    /** The part of a device interval inside the binding's validity, or null. */
    public static HealthInterval clip(HealthInterval i, LoopBindings.Binding b) {
        long from = Math.max(i.fromMs, b.validFromMs);
        Long to = i.toMs == null ? b.validToMs : (b.validToMs == null ? i.toMs : Long.valueOf(Math.min(i.toMs, b.validToMs)));
        if (to != null && to <= from) return null;
        HealthInterval c = i.copy();
        c.fromMs = from;
        c.toMs = to;
        if (to != null && i.toMs == null) c.boundaryKind = "BINDING_ENDED";
        return c;
    }

    /** A device linked but never reported: NOT_CHECKED over the binding's validity (never healthy). */
    static HealthInterval notChecked(LoopBindings.Binding b) {
        HealthInterval i = new HealthInterval();
        i.deviceId = b.deviceId;
        i.fromMs = b.validFromMs;
        i.toMs = b.validToMs;
        i.boundaryKind = b.validToMs == null ? "OPEN" : "BINDING_ENDED";
        i.healthStateId = "NOT_CHECKED";
        return i;
    }

    /** The absence of a binding is a fact worth publishing: NOT_CONFIGURED, never manufactured health. */
    public static String notConfigured(ObjectMapper m, String loopId, String role, long emittedAtMs) {
        ObjectNode n = m.createObjectNode();
        n.put("record_kind", LOOP_CONTEXT);
        n.put(KEY_FIELD, "loop:" + loopId + ":" + role);
        n.put("loop_id", loopId);
        n.put("role", role);
        n.put("signal_id", loopId + "." + role);
        n.put("binding_id", "");
        n.put("device_id", "");
        n.put("transition", "BINDING");
        HealthEligibilityPolicy.Result r = HealthEligibilityPolicy.notConfigured();
        n.put("eligibility", r.eligibility);
        n.put("descriptive_eligibility", r.descriptive);
        n.put("reason", r.reason);
        n.putNull("interval");
        stamp(n, emittedAtMs);
        return n.toString();
    }

    /** CHG-304: the same for a version-2 binding with no lanes, stamped with the loop's switch (an H2 record). */
    public static String notConfigured(ObjectMapper m, LoopBindings lb, String role, long emittedAtMs) {
        try {
            ObjectNode n = (ObjectNode) m.readTree(notConfigured(m, lb.loopId, role, emittedAtMs));
            n.put("health_mode", lb.healthMode);
            n.put("health_mode_history", HealthModes.toJson(lb.modeHistory));
            return n.toString();
        } catch (java.io.IOException e) {
            throw new IllegalStateException(e);
        }
    }

    private static void stamp(ObjectNode n, long emittedAtMs) {
        BuildIdentity id = BuildIdentity.current();
        n.put("emitted_at_ms", emittedAtMs);
        n.put("sourceCommit", id.sourceCommit);
        n.put("jarSha256", id.jarSha256);
        n.put("contractVersion", BuildIdentity.CONTRACT_VERSION);
    }
}
