package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.health.HealthEffects;
import com.ams.flink.cplm.health.HealthMask;
import com.ams.flink.cplm.health.HealthTimeline;
import com.ams.flink.cplm.health.LaneShare;
import com.ams.flink.cplm.health.LoopHealthContextRecord;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.io.Serializable;
import java.util.Collections;
import java.util.Map;
import java.util.TreeMap;

/**
 * v2.5 Task 1H.5 (spec v6 §4.6/§4.7): the Instrumental health context a verdict was formed under,
 * per signal role - the G11 "health lanes". Carried verbatim on the gate result so the workbench
 * shows what Flink knew, and used by fusion in exactly two ways: a PV that is INELIGIBLE
 * (fault affecting the measurement) excludes the window; LIMITED / not configured are flagged,
 * never treated as OK. Absence of health is {@code configured=false}, which the UI renders as
 * NOT_CONFIGURED - never as a healthy instrument.
 */
public final class HealthLanes implements Serializable {
    private static final long serialVersionUID = 2L;

    /**
     * role -> latest context for that role (PV, SP, OP, VP, MODE). Public, mutable, no-arg
     * constructor: this class rides inside CplmGateResult between chained operators, and Flink's
     * chained copy rebuilds non-POJO values without running a constructor (a final unmodifiable
     * map came back null on the lab). Every reader below tolerates null.
     */
    public Map<String, LoopHealthContextRecord> byRole = new TreeMap<>();

    /**
     * CHG-302 (H2.3): true when the lanes were read ACROSS the window from an H2 timeline ({@link #windowed}); false for
     * the old reading (the newest record per role), which keeps its exact old behaviour and JSON.
     */
    public boolean windowed;
    public long windowStartMs;
    public long windowEndMs;
    /** lane -> its share of the window under each state (only when {@link #windowed}). */
    public Map<String, LaneShare> shares = new TreeMap<>();
    /**
     * CHG-410 (R02 12.3): true for the watch-only reading that is applied anyway - only the used PV's lane, so unusable
     * (F / BAD) or simulated (C) PV time is excluded while every other health effect stays watch-only.
     */
    public boolean mandatory;
    /**
     * CHG-414: the timeline the window was read from, kept for span and interval queries ({@link #shareOver},
     * {@link #mask}) inside the same step; transient (never serialized, absent after a chained copy - then the window
     * reading answers).
     */
    public transient HealthTimeline timeline;
    /**
     * CHG-410: the used PV's masked intervals over the window ({@link HealthMask#toJson}), computed when the window is
     * read so the published JSON never depends on whether the transient timeline survived a copy; null = no PV lane.
     */
    public String pvMaskJson;
    private static final ObjectMapper JSON = new ObjectMapper();

    public HealthLanes() {}

    public static HealthLanes none() { return new HealthLanes(); }

    /** CHG-302: the lanes of an H2 timeline over [start, end) - the shares, plus the newest record per lane for display. */
    public static HealthLanes windowed(HealthTimeline t, long start, long end) {
        HealthLanes h = of(t.newestPerLane(start, end));
        h.windowed = true;
        h.windowStartMs = start;
        h.windowEndMs = end;
        h.shares.putAll(t.shares(start, end));
        h.timeline = t;
        if (HealthEffects.pvLane(h) != null) h.pvMaskJson = t.mask("PV", start, end).toJson(JSON.createObjectNode()).toString();
        return h;
    }

    /**
     * CHG-410 (R02 12.3, H4/H10): the part of a watch-only reading that is applied anyway - the used PV's lane, when that
     * PV was invalid (F / BAD) or in a function check / simulation (C) in the window; null when it was not.
     */
    public static HealthLanes mandatory(HealthLanes w) {
        if (w == null || !w.windowed || !HealthEffects.pvExcluded(w)) return null;
        HealthLanes h = new HealthLanes();
        h.windowed = true;
        h.mandatory = true;
        h.windowStartMs = w.windowStartMs;
        h.windowEndMs = w.windowEndMs;
        h.shares.put("PV", w.share("PV"));
        LoopHealthContextRecord pv = w.roles().get("PV");
        if (pv != null) h.byRole.put("PV", pv);
        h.timeline = w.timeline;
        h.pvMaskJson = w.pvMaskJson;
        return h;
    }

    /** CHG-414: a lane over [start, end) - from the timeline when held, else the window reading. */
    public LaneShare shareOver(String lane, long start, long end) {
        if (timeline != null && end > start && (start != windowStartMs || end != windowEndMs)) {
            return timeline.shares(start, end).get(lane);
        }
        return share(lane);
    }

    /** CHG-414: the unusable intervals of a lane over [start, end) ({@link HealthMask#unknown} without a timeline). */
    public HealthMask mask(String lane, long start, long end) {
        if (timeline == null || lane == null) return HealthMask.unknown(lane, start, end);
        return timeline.mask(lane, start, end);
    }

    public Map<String, LaneShare> laneShares() {
        return shares == null ? Collections.emptyMap() : shares;
    }

    public LaneShare share(String lane) {
        return laneShares().get(lane);
    }

    public static HealthLanes of(Map<String, LoopHealthContextRecord> byRole) {
        HealthLanes h = new HealthLanes();
        if (byRole != null) h.byRole.putAll(byRole);
        return h;
    }

    public Map<String, LoopHealthContextRecord> roles() {
        return byRole == null ? Collections.emptyMap() : byRole;
    }

    /** True when at least one role has a context record with a device bound (NOT_CONFIGURED records do not count). */
    public boolean configured() {
        if (windowed) return !laneShares().isEmpty();
        for (LoopHealthContextRecord r : roles().values()) if (r != null && !r.isNotConfigured()) return true;
        return false;
    }

    public LoopHealthContextRecord pv() { return roles().get("PV"); }

    /** The measurement itself is under a fault affecting it: the window cannot be diagnosed. */
    public boolean pvIneligible() {
        if (windowed) return HealthEffects.pvExcluded(this);
        LoopHealthContextRecord pv = pv();
        return pv != null && pv.isIneligible();
    }

    /** Any bound role is LIMITED (C/S, stale, unknown collection): findings carry a caveat. */
    public boolean anyLimited() {
        if (windowed) return HealthEffects.ownLimited(this);
        for (LoopHealthContextRecord r : roles().values()) if (r != null && r.isLimited()) return true;
        return false;
    }

    public String pvReason() {
        if (windowed) return HealthEffects.pvReason(this);
        LoopHealthContextRecord pv = pv();
        return pv == null ? "" : pv.reason;
    }

    public ObjectNode toJson(ObjectMapper m) {
        ObjectNode n = m.createObjectNode();
        n.put("configured", configured());
        LoopHealthContextRecord pv = pv();
        n.put("pv_eligibility", pv == null ? "NOT_CONFIGURED" : pv.eligibility);
        ObjectNode roles = m.createObjectNode();
        for (Map.Entry<String, LoopHealthContextRecord> e : roles().entrySet()) {
            LoopHealthContextRecord r = e.getValue();
            if (r == null) continue;
            ObjectNode o = m.createObjectNode();
            o.put("device_id", r.deviceId);
            o.put("binding_id", r.bindingId);
            o.put("eligibility", r.eligibility);
            o.put("descriptive_eligibility", r.descriptiveEligibility);
            o.put("reason", r.reason);
            if (r.hasInterval) {
                o.put("from_ms", r.fromMs);
                if (r.toMs != null) o.put("to_ms", r.toMs); else o.putNull("to_ms");
                ArrayNode flags = m.createArrayNode();
                for (String f : r.activeFlags) flags.add(f);
                o.set("active_flags", flags);
                o.put("collection_state", r.collectionState);
                o.put("measurement_impact", r.measurementImpact);
                o.put("health_state_id", r.healthStateId);
                o.put("revision", r.revision);
            } else {
                o.putNull("from_ms");
            }
            roles.set(e.getKey(), o);
        }
        n.set("roles", roles);
        // CHG-302: the window reading, only for an H2 timeline with a linked lane (so an unlinked loop reads as before)
        if (windowed && configured()) {
            ObjectNode w = n.putObject("window");
            w.put("start_ms", windowStartMs);
            w.put("end_ms", windowEndMs);
            ObjectNode lanes = n.putObject("lanes");
            for (Map.Entry<String, LaneShare> e : laneShares().entrySet()) e.getValue().toJson(lanes.putObject(e.getKey()));
            com.ams.flink.cplm.health.HealthEffects.writeEffects(n, this);
            // CHG-410..414: applied in watch-only (used PV unusable), the PV's masked intervals, simulation coverage (D11)
            if (mandatory) n.put("mandatory", true);
            if (pvMaskJson != null) {
                try {
                    n.set("pv_mask", m.readTree(pvMaskJson));
                } catch (java.io.IOException e) {
                    throw new IllegalStateException(e);
                }
            }
            n.put("simulation_coverage", HealthMask.SIMULATION_COVERAGE);
        }
        return n;
    }
}
