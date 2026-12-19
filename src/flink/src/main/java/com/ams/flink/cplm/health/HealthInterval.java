package com.ams.flink.cplm.health;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.List;

/**
 * One device status interval (spec v6 §4.5): it begins at the SUPPORTED observed time and ends
 * on an explicit newer state, a freshness expiry or a source-offline boundary. Revisions
 * (late corrections) are separate rows; the original belief is never overwritten.
 */
public final class HealthInterval implements Serializable {
    private static final long serialVersionUID = 1L;
    public static final String NO_ACTIVE_DIAGNOSTIC = "NO_ACTIVE_DIAGNOSTIC";

    public String tenantId = "";
    public String site = "";
    public String deviceId = "";
    public long fromMs;
    public Long toMs;
    /** NEWER_STATE | FRESHNESS_EXPIRED | SOURCE_OFFLINE | OPEN */
    public String boundaryKind = "OPEN";
    public List<String> activeFlags = new ArrayList<>();
    public String nativeStatus = "";
    /** VERIFIED | STALE | UNKNOWN | OFFLINE */
    public String collectionState = "UNKNOWN";
    /** VALID | INVALID | DEGRADED | UNKNOWN */
    public String measurementImpact = "UNKNOWN";
    /** NO_ACTIVE_DIAGNOSTIC, or a hash-like id of the flags+diagnostics set. */
    public String healthStateId = "";
    public List<String> affectedVariableIds = new ArrayList<>();
    public List<String> diagnosticIds = new ArrayList<>();
    public String fromObservationId = "";
    public boolean stateComplete;
    public long verifiedAtMs;
    public long producerEpoch;
    public int revision = 1;
    /**
     * CHG-300 (H2.1 fault 2): each diagnostic's own flags, affected variables and impact. The pooled lists above stay
     * for display; the policy judges every diagnostic on its own, so a whole-device fault is never cancelled by a
     * second diagnostic on another variable. Empty for intervals built before H2 (the policy then reads the pooled lists).
     */
    public List<DiagnosticFlags> diagnostics = new ArrayList<>();
    /** CHG-300 (plan 4.3): PRM code 30 - the last real state is kept and this mark added; never a failure. */
    public boolean noComm;
    public Long noCommSinceMs;
    public String producerId = "";
    /** CHG-300 (H1 hook 2): a change-only producer (PRM): no freshness expiry, ordered by observed time. */
    public boolean changeOnly;
    /**
     * CHG-412 (R02 14, H8): the record this interval rests on, with observation time and receipt time kept apart - the
     * observation time is when the source saw the state (PRM: corrected ts_start), the receipt time when the gateway got
     * the message. Freshness is judged from the observation / verification time, never from receipt. 0 / "" = unknown.
     */
    public long observedAtMs;
    public long receivedAtMs;
    public String sourceId = "";
    /** The source's mapping version (PRM adapter: prm-1), so a later mapping change is traceable. */
    public String mappingVersion = "";

    /** One diagnostic's own evidence (Flink POJO). */
    public static final class DiagnosticFlags implements Serializable {
        private static final long serialVersionUID = 1L;
        public List<String> flags = new ArrayList<>();
        public List<String> affectedVariableIds = new ArrayList<>();
        public String measurementImpact = "UNKNOWN";
        /** CHG-411 (R02 12.3): the exact source diagnostic - code, category and text - kept, never reduced to the letter. */
        public String nativeCode = "";
        public String nativeCategory = "";
        public String message = "";

        public DiagnosticFlags() {}

        public DiagnosticFlags(List<String> flags, List<String> affected, String impact) {
            this.flags = new ArrayList<>(flags);
            this.affectedVariableIds = new ArrayList<>(affected);
            this.measurementImpact = impact == null ? "UNKNOWN" : impact;
        }

        public DiagnosticFlags withText(String code, String category, String text) {
            this.nativeCode = code == null ? "" : code;
            this.nativeCategory = category == null ? "" : category;
            this.message = text == null ? "" : text;
            return this;
        }

        DiagnosticFlags copy() {
            return new DiagnosticFlags(flags, affectedVariableIds, measurementImpact).withText(nativeCode, nativeCategory, message);
        }

        /** "code (category): text", the parts that are known. */
        public String describe() {
            StringBuilder b = new StringBuilder(nativeCode);
            if (!nativeCategory.isEmpty()) b.append(b.length() > 0 ? " " : "").append("(").append(nativeCategory).append(")");
            if (!message.isEmpty()) b.append(b.length() > 0 ? ": " : "").append(message);
            return b.toString();
        }
    }

    public HealthInterval copy() {
        HealthInterval c = new HealthInterval();
        c.tenantId = tenantId; c.site = site; c.deviceId = deviceId; c.fromMs = fromMs; c.toMs = toMs;
        c.boundaryKind = boundaryKind; c.activeFlags = new ArrayList<>(activeFlags); c.nativeStatus = nativeStatus;
        c.collectionState = collectionState; c.measurementImpact = measurementImpact; c.healthStateId = healthStateId;
        c.affectedVariableIds = new ArrayList<>(affectedVariableIds); c.diagnosticIds = new ArrayList<>(diagnosticIds);
        c.fromObservationId = fromObservationId; c.stateComplete = stateComplete; c.verifiedAtMs = verifiedAtMs;
        c.producerEpoch = producerEpoch; c.revision = revision;
        for (DiagnosticFlags d : diagnostics) c.diagnostics.add(d.copy());
        c.noComm = noComm; c.noCommSinceMs = noCommSinceMs; c.producerId = producerId; c.changeOnly = changeOnly;
        c.observedAtMs = observedAtMs; c.receivedAtMs = receivedAtMs; c.sourceId = sourceId; c.mappingVersion = mappingVersion;
        return c;
    }

    public ObjectNode toJson(ObjectMapper m) {
        ObjectNode n = m.createObjectNode();
        n.put("tenant_id", tenantId);
        n.put("site", site);
        n.put("device_id", deviceId);
        n.put("from_ms", fromMs);
        if (toMs == null) n.putNull("to_ms"); else n.put("to_ms", toMs);
        n.put("boundary_kind", boundaryKind);
        ArrayNode f = n.putArray("active_flags");
        for (String s : activeFlags) f.add(s);
        n.put("native_status", nativeStatus);
        n.put("collection_state", collectionState);
        n.put("measurement_impact", measurementImpact);
        n.put("health_state_id", healthStateId);
        ArrayNode a = n.putArray("affected_variable_ids");
        for (String s : affectedVariableIds) a.add(s);
        ArrayNode d = n.putArray("diagnostic_ids");
        for (String s : diagnosticIds) d.add(s);
        n.put("from_observation_id", fromObservationId);
        n.put("state_complete", stateComplete);
        n.put("verified_at_ms", verifiedAtMs);
        n.put("producer_epoch", producerEpoch);
        n.put("revision", revision);
        // CHG-300: written only when set, so an interval of a pre-H2 kind renders as before
        if (!diagnostics.isEmpty()) {
            ArrayNode ds = n.putArray("diagnostics");
            for (DiagnosticFlags dg : diagnostics) {
                ObjectNode x = ds.addObject();
                ArrayNode xf = x.putArray("flags");
                for (String v : dg.flags) xf.add(v);
                ArrayNode xa = x.putArray("affected_variable_ids");
                for (String v : dg.affectedVariableIds) xa.add(v);
                x.put("measurement_impact", dg.measurementImpact);
                // CHG-411: written only when known (an interval of a pre-R02 kind renders as before)
                if (!dg.nativeCode.isEmpty()) x.put("native_code", dg.nativeCode);
                if (!dg.nativeCategory.isEmpty()) x.put("native_category", dg.nativeCategory);
                if (!dg.message.isEmpty()) x.put("message", dg.message);
            }
        }
        if (noComm) {
            n.put("no_comm", true);
            if (noCommSinceMs != null) n.put("no_comm_since_ms", noCommSinceMs);
        }
        if (changeOnly) n.put("change_only", true);
        if (producerId != null && !producerId.isEmpty()) n.put("producer_id", producerId);
        // CHG-412: observation time and receipt time apart; source and mapping version (written only when known)
        if (observedAtMs > 0) n.put("observed_at_ms", observedAtMs);
        if (receivedAtMs > 0) n.put("received_at_ms", receivedAtMs);
        if (sourceId != null && !sourceId.isEmpty()) n.put("source_id", sourceId);
        if (mappingVersion != null && !mappingVersion.isEmpty()) n.put("mapping_version", mappingVersion);
        return n;
    }
}
