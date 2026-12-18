package com.ams.flink.cplm.health;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.List;

/**
 * CHG-304 (H2.4): the watch-only switch as the engine sees it. cplm-api resolves it per loop (the unit's override, else
 * the site row, else WATCH) and sends the loop's timeline with the bindings ({@code health_mode_history}: ascending
 * {@code {mode, from_ms}} steps). A window is judged with health only when the mode in force at its END is ENFORCE, so
 * a recalculation of an old window uses the mode that was in force then. No timeline, or a time before its first step,
 * is WATCH: health is shown and recorded but changes no result.
 */
public final class HealthModes {
    public static final String WATCH = "WATCH";
    public static final String ENFORCE = "ENFORCE";
    private static final ObjectMapper MAPPER = new ObjectMapper();

    /** One step of the timeline (Flink POJO). */
    public static final class Step implements Serializable {
        private static final long serialVersionUID = 1L;
        public String mode = WATCH;
        public long fromMs;

        public Step() {}

        public Step(String mode, long fromMs) {
            this.mode = normalize(mode);
            this.fromMs = fromMs;
        }
    }

    private HealthModes() {
    }

    public static String normalize(String mode) {
        return ENFORCE.equalsIgnoreCase(mode == null ? "" : mode.trim()) ? ENFORCE : WATCH;
    }

    public static List<Step> parse(JsonNode history) {
        List<Step> out = new ArrayList<>();
        if (history == null || !history.isArray()) return out;
        for (JsonNode n : history) out.add(new Step(n.path("mode").asText(WATCH), n.path("from_ms").asLong(0)));
        out.sort(Comparator.comparingLong(x -> x.fromMs));
        return out;
    }

    /** The timeline from its JSON text (as it rides a LOOP_CONTEXT record); empty on anything unreadable. */
    public static List<Step> parse(String json) {
        if (json == null || json.isEmpty()) return new ArrayList<>();
        try {
            return parse(MAPPER.readTree(json));
        } catch (Exception e) {
            return new ArrayList<>();
        }
    }

    public static String toJson(List<Step> steps) {
        ArrayNode a = MAPPER.createArrayNode();
        if (steps != null) for (Step s : steps) a.addObject().put("mode", s.mode).put("from_ms", s.fromMs);
        return a.toString();
    }

    /** The mode in force at {@code atMs}. */
    public static String at(List<Step> steps, long atMs) {
        String mode = WATCH;
        if (steps == null) return mode;
        for (Step s : steps) {
            if (s.fromMs <= atMs) mode = s.mode;
            else break;
        }
        return mode;
    }

    public static boolean enforced(List<Step> steps, long atMs) {
        return ENFORCE.equals(at(steps, atMs));
    }
}
