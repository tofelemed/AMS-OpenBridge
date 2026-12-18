package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import com.ams.flink.cplm.identity.BuildIdentity;
import com.ams.flink.cplm.health.HealthEffects;
import com.ams.flink.cplm.health.LoopHealthContext;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeSet;

/**
 * CHG-304 (H2.4): the watch-only record. For a loop with a linked device the fusion job fuses each window twice - once
 * as it publishes it (without health in WATCH, with it in ENFORCE) and once the other way - and, when the two verdicts
 * differ, writes one {@code HEALTH_EFFECT} record on the instrument-health context topic (key
 * {@code effect:<loop>:<window kind>}); cplm-api keeps every such record (cpm.instrument_health_effect) for the two-week
 * watch review: which windows health WOULD change (WATCH) or DID change (ENFORCE), and how. The published verdict never
 * depends on this record.
 */
public final class HealthEffectRecord {
    public static final String RECORD_KIND = "HEALTH_EFFECT";

    private HealthEffectRecord() {
    }

    /** The verdict fields compared (what a reader of the result would see change). */
    static Map<String, String> verdict(CplmGateResult r) {
        Map<String, String> m = new LinkedHashMap<>();
        m.put("diagnosis", r.diagnosis);
        m.put("severity", r.severity);
        m.put("selected_family", r.selectedFamily);
        m.put("confidence", String.valueOf(Math.round(r.confidence * 1000) / 1000.0));
        String[] gates = {r.gate0Status, r.gate1Status, r.gate2Status, r.gate2rStatus, r.gate3Status, r.gate4Status, r.gate5Status,
                r.gate6Status, r.gate7Status, r.gate8Status, r.gate9Status, r.gate10Status, r.gate11Status, r.gate12Status,
                r.gate13Status, r.gate14Status, r.gate15Status};
        String[] names = {"G0", "G1", "G2", "G2r", "G3", "G4", "G5", "G6", "G7", "G8", "G9", "G10", "G11", "G12", "G13", "G14", "G15"};
        for (int i = 0; i < gates.length; i++) m.put(names[i], gates[i]);
        m.put("cascade_cause", r.cascade == null ? null : r.cascade.cause);
        return m;
    }

    /** The names of the verdict fields that differ, plus "flags" when the observability flags differ. */
    public static List<String> changed(CplmGateResult a, CplmGateResult b) {
        List<String> out = new ArrayList<>();
        Map<String, String> va = verdict(a), vb = verdict(b);
        for (String k : va.keySet()) if (!java.util.Objects.equals(va.get(k), vb.get(k))) out.add(k);
        if (!flagsOf(a).equals(flagsOf(b))) out.add("flags");
        return out;
    }

    /** The flags compared: all but HEALTH_NOT_CONFIGURED, which only says whether lanes were passed at all (else every
     *  watched window of a linked loop would differ by it alone). */
    private static TreeSet<String> flagsOf(CplmGateResult r) {
        TreeSet<String> s = new TreeSet<>(r.observabilityFlags);
        s.remove(NOT_CONFIGURED_FLAG);
        return s;
    }

    static final String NOT_CONFIGURED_FLAG = "HEALTH_NOT_CONFIGURED";

    /** A repeated effect is written again at most every 12 h of window time (the Long job marks every 15 min). */
    public static final long REPEAT_MS = 12L * 3_600_000L;

    /** What makes two effect records the same for the review: applied, what changed, the effects, both diagnoses. */
    public static String signature(ObjectMapper m, String json) {
        try {
            org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode n = m.readTree(json);
            return n.path("applied").asText() + "|" + n.path("changed") + "|" + n.path("effects") + "|"
                    + n.path("with").path("diagnosis").asText() + "|" + n.path("without").path("diagnosis").asText();
        } catch (Exception e) {
            return json;
        }
    }

    /**
     * CHG-304: whether the fusion job writes this effect record. A new or different effect always; the same effect again
     * after {@link #REPEAT_MS} of window time (so ~2 rows a day per loop and kind for a lasting effect, not 96).
     *
     * @param last the kept "{windowEndMs}|{signature}" of the last record written for this kind, or null
     */
    public static boolean write(String last, String signature, long windowEndMs) {
        if (last == null) return true;
        int bar = last.indexOf('|');
        if (bar < 0 || !last.substring(bar + 1).equals(signature)) return true;
        long lastEnd;
        try {
            lastEnd = Long.parseLong(last.substring(0, bar));
        } catch (NumberFormatException e) {
            return true;
        }
        return windowEndMs < lastEnd || windowEndMs - lastEnd >= REPEAT_MS;
    }

    /**
     * The record, or null when health changes nothing in this window.
     *
     * @param with    the verdict fused with the health lanes
     * @param without the verdict fused without them
     * @param applied whether the published verdict is {@code with} (ENFORCE)
     */
    public static String json(ObjectMapper m, CplmLongDiagnosticsResult longD, CplmGateResult with, CplmGateResult without,
                              HealthLanes lanes, boolean applied, long emittedAtMs) {
        List<String> changed = changed(with, without);
        if (changed.isEmpty()) return null;
        ObjectNode n = m.createObjectNode();
        n.put("record_kind", RECORD_KIND);
        n.put(LoopHealthContext.KEY_FIELD, "effect:" + longD.loopId + ":" + longD.windowKind);
        n.put("loop_id", longD.loopId);
        n.put("window_kind", longD.windowKind);
        n.put("window_start_ms", longD.windowStartMs);
        n.put("window_end_ms", longD.windowEndMs);
        n.put("health_mode", applied ? "ENFORCE" : "WATCH");
        n.put("applied", applied);
        ArrayNode c = n.putArray("changed");
        for (String s : changed) c.add(s);
        ArrayNode e = n.putArray("effects");
        for (String s : HealthEffects.effects(lanes)) e.add(s);
        n.set("with", side(m, with));
        n.set("without", side(m, without));
        n.set("lanes", lanes.toJson(m));
        n.put("emitted_at_ms", emittedAtMs);
        BuildIdentity id = BuildIdentity.current();
        n.put("sourceCommit", id.sourceCommit);
        n.put("jarSha256", id.jarSha256);
        n.put("contractVersion", BuildIdentity.CONTRACT_VERSION);
        return n.toString();
    }

    private static ObjectNode side(ObjectMapper m, CplmGateResult r) {
        ObjectNode o = m.createObjectNode();
        for (Map.Entry<String, String> e : verdict(r).entrySet()) {
            if (e.getValue() == null) o.putNull(e.getKey()); else o.put(e.getKey(), e.getValue());
        }
        ArrayNode f = o.putArray("flags");
        for (String s : new TreeSet<>(r.observabilityFlags)) f.add(s);
        return o;
    }
}
