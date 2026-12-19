package com.ams.flink.cplm.structure;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.List;

/**
 * CHG-348 (loop types Phase 4, item 4.4): the cascade state of a window as runs of one state - what Replay, the Window
 * Inspector and the historical rebuild draw under both loops' signals. Built from the pair timeline (the slave's instants,
 * {@link PairTimeline}): a run starts at the first instant in a state and ends at the first instant of the next state
 * (the window's last instant for the last run). At most {@link #MAX_SEGMENTS} runs are kept, the rest is cut and
 * {@code state_segments_truncated} says so; the state shares stay exact.
 *
 * Written on the pair record ({@code cascade.state_segments}: [{from_ms, to_ms, state}]) of cascade members only, so a
 * standalone loop's result is unchanged.
 */
public final class PairStateSegments {
    /** 288 = one change every 5 min of a 24 h window. */
    public static final int MAX_SEGMENTS = 288;

    private PairStateSegments() {
    }

    /** Fills {@code a.stateSegFrom / stateSegTo / stateSegState / stateSegTruncated} from the timeline. */
    static void fill(PairAssessment a, PairTimeline t) {
        List<long[]> spans = new ArrayList<>();
        List<String> states = new ArrayList<>();
        boolean truncated = false;
        int n = t.size();
        int i = 0;
        while (i < n) {
            int j = i;
            while (j + 1 < n && t.state[j + 1] == t.state[i]) j++;
            long to = j + 1 < n ? t.ts[j + 1] : t.ts[j];
            if (spans.size() == MAX_SEGMENTS) {
                truncated = true;
                break;
            }
            spans.add(new long[]{t.ts[i], to});
            states.add(t.state[i].name());
            i = j + 1;
        }
        a.stateSegFrom = new long[spans.size()];
        a.stateSegTo = new long[spans.size()];
        for (int k = 0; k < spans.size(); k++) {
            a.stateSegFrom[k] = spans.get(k)[0];
            a.stateSegTo[k] = spans.get(k)[1];
        }
        a.stateSegState = states.toArray(new String[0]);
        a.stateSegTruncated = truncated;
    }

    static void write(PairAssessment a, ObjectNode o) {
        if (a.stateSegState == null) return;                     // a record read from a jar before Phase 4
        ArrayNode arr = o.putArray("state_segments");
        for (int k = 0; k < a.stateSegState.length; k++) {
            ObjectNode s = arr.addObject();
            s.put("from_ms", a.stateSegFrom[k]);
            s.put("to_ms", a.stateSegTo[k]);
            s.put("state", a.stateSegState[k]);
        }
        o.put("state_segments_truncated", a.stateSegTruncated);
    }

    static void read(JsonNode n, PairAssessment a) {
        JsonNode arr = n.path("state_segments");
        if (!arr.isArray()) return;
        int m = arr.size();
        a.stateSegFrom = new long[m];
        a.stateSegTo = new long[m];
        a.stateSegState = new String[m];
        for (int k = 0; k < m; k++) {
            JsonNode s = arr.get(k);
            a.stateSegFrom[k] = s.path("from_ms").asLong();
            a.stateSegTo[k] = s.path("to_ms").asLong();
            a.stateSegState[k] = s.path("state").asText(CascadeState.UNKNOWN.name());
        }
        a.stateSegTruncated = n.path("state_segments_truncated").asBoolean(false);
    }
}
