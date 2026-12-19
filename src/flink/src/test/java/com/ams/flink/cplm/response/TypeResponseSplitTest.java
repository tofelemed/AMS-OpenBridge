package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.junit.Test;

import java.util.ArrayList;
import java.util.List;

import static com.ams.flink.cplm.response.LoopTypesPhase3ParityTest.digest;
import static com.ams.flink.cplm.response.LoopTypesPhase3ParityTest.live;
import static com.ams.flink.cplm.response.LoopTypesPhase3ParityTest.replay;
import static com.ams.flink.cplm.response.TypeResponseSim.censor;
import static com.ams.flink.cplm.response.TypeResponseSim.parse;
import static com.ams.flink.cplm.response.TypeResponseSim.steps;
import static com.ams.flink.cplm.response.TypeResponseSim.structure;
import static com.ams.flink.cplm.response.TypeResponseSim.withStructure;
import static com.ams.flink.cplm.response.TypeResponseSim.withoutStamp;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * CHG-365 (loop types Phase 5, item 5.6), split range through the real live operator: one model per side. Valve A opens as the
 * output falls below 50 %, valve B as it rises above 50 % (dead band 2 pp): set-point steps on side A (output 38 / 43), one
 * step across the split (43 -> 60) and steps on side B (60 / 65).
 */
public class TypeResponseSplitTest {
    static final String L = "PIC30320";
    static final int SECONDS = 2 * 3600;

    static double sp(int t) {
        if (t < 600) return 38;
        if (t < 1800) return 43;
        if (t < 3000) return 38;
        if (t < 4200) return 43;
        if (t < 5400) return 60;
        if (t < 6600) return 65;
        return 60;
    }

    static CplmLoopStructure split(boolean points) {
        return structure("SPLIT_RANGE", "MASTER", m -> {
            if (!points) return;
            m.aClosedAt = 50.0;
            m.aOpenAt = 0.0;
            m.bClosedAt = 50.0;
            m.bOpenAt = 100.0;
            m.splitDeadBand = 2.0;
        });
    }

    static List<CplmNormalizedSample> samples(CplmLoopStructure st) {
        List<CplmNormalizedSample> in = steps(L, SECONDS, TypeResponseSplitTest::sp);
        return st == null ? in : withStructure(in, st);
    }

    static String holdoutState(JsonNode r) {
        return r.path("subgates").path("E").path("state").asText() + ":" + r.path("subgates").path("E").path("outputs").path("reason").asText();
    }

    @Test
    public void eachSideIsModelledAgainstItsOwnHistoryAndACrossingIsCensored() throws Exception {
        List<JsonNode> r = parse(live(samples(split(true))).results);
        List<JsonNode> alone = parse(live(samples(null)).results);
        assertEquals("the capture is unchanged: the same events", alone.size(), r.size());
        List<JsonNode> a = new ArrayList<>(), b = new ArrayList<>();
        boolean crossed = false;
        for (int i = 0; i < r.size(); i++) {
            JsonNode x = r.get(i), c = x.path("structure");
            assertEquals(alone.get(i).path("event_id"), x.path("event_id"));
            assertEquals("SPLIT_RANGE", c.path("kind").asText());
            assertEquals("CONTROLLER_OUTPUT", c.path("input").asText());
            assertEquals(50.0, c.path("split_points").path("a_closed_at").asDouble(), 0);
            assertEquals("OP_TO_PV", x.path("path_id").asText());
            String side = c.path("side").asText();
            if ("CROSSED".equals(side)) {
                crossed = true;
                assertTrue(c.path("holdout_key").isNull());
                if ("COMPLETE".equals(alone.get(i).path("subgates").path("B").path("outputs").path("capture_state").asText())) {
                    assertEquals("SPLIT_POINT_CROSSED", censor(x));
                    assertEquals("CENSORED", x.path("evaluation_state").asText());
                }
            } else if ("A".equals(side)) {
                assertEquals("SIDE_A", c.path("holdout_key").asText());
                a.add(x);
            } else {
                assertEquals("B", side);
                assertEquals("SIDE_B", c.path("holdout_key").asText());
                b.add(x);
            }
        }
        assertTrue("the 43 -> 60 step crosses the split", crossed);
        assertTrue("side A events", a.size() >= 2);
        assertTrue("side B events", b.size() >= 2);
        // the first side B event has no side B history yet, although side A events came before it
        assertEquals("WAITING:NO_INDEPENDENT_EVENT_YET", holdoutState(b.get(0)));
        assertEquals("EVALUATED", r.get(r.indexOf(b.get(1))).path("subgates").path("E").path("state").asText());
        assertEquals("WAITING:NO_INDEPENDENT_EVENT_YET", holdoutState(a.get(0)));
        assertEquals("EVALUATED", a.get(1).path("subgates").path("E").path("state").asText());
        // standalone, the same first side B event is checked against the event before it (side A / the crossing)
        int firstB = r.indexOf(b.get(0));
        assertEquals("EVALUATED", alone.get(firstB).path("subgates").path("E").path("state").asText());
    }

    @Test
    public void withoutSplitPointsTheLoopIsStandalonePlusTheReason() throws Exception {
        List<String> r = live(samples(split(false))).results;
        assertEquals(digest(live(samples(null)).results), digest(withoutStamp(r)));
        assertFalse(r.isEmpty());
        for (JsonNode x : parse(r)) {
            JsonNode c = x.path("structure");
            assertEquals("SPLIT_POINTS_MISSING", c.path("reason").asText());
            assertEquals("OWN_OUTPUT", c.path("input").asText());
            assertTrue(c.path("side").isMissingNode());
        }
    }

    @Test
    public void theReplayDecidesAsLive() throws Exception {
        List<JsonNode> l = parse(live(samples(split(true))).results);
        List<JsonNode> r = parse(replay(samples(split(true))));
        assertEquals(l.size(), r.size());
        for (int i = 0; i < l.size(); i++) {
            assertEquals(l.get(i).path("event_id"), r.get(i).path("event_id"));
            assertEquals(censor(l.get(i)), censor(r.get(i)));
            assertEquals(holdoutState(l.get(i)), holdoutState(r.get(i)));
            assertEquals(l.get(i).path("structure"), r.get(i).path("structure"));
        }
    }
}
