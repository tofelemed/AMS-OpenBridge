package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.LiveEventRig;
import com.ams.flink.cplm.config.BackfillBundles;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;

import static com.ams.flink.cplm.backfill.GoldenDay.DAY;
import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.HOUR;
import static com.ams.flink.cplm.backfill.GoldenDay.LAST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.MIN;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static com.ams.flink.cplm.backfill.ResponseDay.FIC4;
import static com.ams.flink.cplm.backfill.ResponseDay.FIC6;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * CHG-235 (Task 4.2 Part A): the System Response events of a recalculation. The job replays the live Response job's
 * per-loop step over the loop's samples in time order and sends each event that closed with its step in the recalculated
 * range [first mark - 24 h, last mark]: the unchanged G12 result, purpose BACKFILL, the run's analysis_run_id, the
 * event id the live capture assigns. The golden test runs a day through the LIVE Response operator in a harness and
 * through the real BATCH job, and requires the same events with the same ids and the same results.
 */
public class RecalcResponseTest {
    static final String RUN_A = CplmBackfillRecalcJobTest.RUN_A, RUN_B = "22222222-2222-2222-2222-222222222222";
    static final long EVENTS_FROM = FIRST_MARK - DAY;

    @Before
    public void reset() {
        FakeHistorian.reset();
    }

    @Test
    public void capture_equals_live_on_golden_day() throws Exception {
        List<String> live = live(ResponseDay.tuplesInTimeOrder(true));
        ResponseDay.registerHistorian(true);
        // cplm-api's two segments: FIC-404 under its bundle, FIC-606 under none
        Map<String, ObjectNode> bounded = new TreeMap<>();
        bounded.putAll(byEvent(RecalcJobRun.job(ResponseDay.args(RUN_A, FIC4, FIRST_MARK, LAST_MARK), Collections.emptyList()).responses, RUN_A));
        bounded.putAll(byEvent(RecalcJobRun.job(ResponseDay.args(RUN_B, FIC6, FIRST_MARK, LAST_MARK), Collections.emptyList()).responses, RUN_B));
        Map<String, ObjectNode> liveInRange = inRange(byEvent(live, null));

        assertEquals("the live events with their step in the range, none missing, none extra", liveInRange.keySet(), bounded.keySet());
        for (String id : liveInRange.keySet()) {
            ObjectNode l = strip(liveInRange.get(id)), b = strip(bounded.get(id));
            if (!l.equals(b)) fail(id + " differs:\n live=" + l + "\n recalc=" + b);
        }

        // the day exercised the capture: complete events, a hole and a lost VP (SOURCE_GAP), manual mode, the bundle, VP
        assertTrue("events: " + bounded.size(), bounded.size() >= 20);
        Set<String> outcomes = new HashSet<>();
        for (ObjectNode n : bounded.values()) outcomes.add(n.path("loop_id").asText() + "|" + state(n));
        assertTrue(outcomes.toString(), outcomes.contains(FIC4 + "|COMPLETE|") && outcomes.contains(FIC6 + "|COMPLETE|"));
        assertTrue("the hole cut an event: " + outcomes, outcomes.contains(FIC4 + "|CENSORED|SOURCE_GAP"));
        assertTrue("manual mode cut an event: " + outcomes, outcomes.contains(FIC4 + "|CENSORED|MODE_TRANSFER"));
        assertTrue("BAD quality took the VP away: " + outcomes, outcomes.contains(FIC6 + "|CENSORED|SOURCE_GAP"));
        for (ObjectNode n : bounded.values()) {
            if (FIC4.equals(n.path("loop_id").asText())) {
                assertEquals("FIC-404's bundle names its events", BackfillBundles.hash(ResponseDay.FIC4_BUNDLE), n.path("bundle_hash").asText());
            } else if ("COMPLETE".equals(n.path("subgates").path("B").path("outputs").path("capture_state").asText())) {
                assertEquals("a good VP is the applied input (the live VP usability rule)", "VP_TO_PV", n.path("path_id").asText());
            }
        }
        // a step just before the range was captured live and is not sent again; the step at 29:42 never closed
        assertTrue(byEvent(live, null).values().stream().anyMatch(n -> n.path("window_start_ms").asLong() < EVENTS_FROM));
        for (ObjectNode n : bounded.values()) assertTrue(n.path("window_start_ms").asLong() < ResponseDay.FIC4_LAST_STEP);
    }

    @Test
    public void response_events_of_gap_are_captured_with_deterministic_ids() throws Exception {
        // live had the 2 h hole, which cut the 10:40 step open; the backfill loaded the hole into the historian
        Map<String, ObjectNode> live = inRange(byEvent(live(ResponseDay.tuplesInTimeOrder(true)), null));
        live.values().removeIf(n -> !FIC4.equals(n.path("loop_id").asText()));
        ResponseDay.registerHistorian(false);
        RecalcPlan p = plan(RUN_A, FIC4, FIRST_MARK, LAST_MARK);
        List<String> first = RecalcJobRun.operator(p, Collections.emptyList()).responses;
        Map<String, ObjectNode> bounded = byEvent(first, RUN_A);

        ObjectNode cut = null;
        for (ObjectNode n : live.values()) if ("CENSORED|SOURCE_GAP".equals(state(n))) cut = n;
        assertNotNull("live censored the step the hole cut", cut);
        String id = cut.path("event_id").asText();
        assertTrue("the same step, the same id (loop, step time, type, bundle)", bounded.containsKey(id));
        assertEquals("the gap's event, now complete", "COMPLETE|", state(bounded.get(id)));
        assertTrue("it closed inside the former hole", bounded.get(id).path("window_end_ms").asLong() < ResponseDay.HOLE_TO);
        assertEquals("every other step keeps its live id", live.keySet(), bounded.keySet());

        // a re-run gives the same events, ids and results (only the fit's wall-clock time differs)
        List<String> second = RecalcJobRun.operator(plan(RUN_A, FIC4, FIRST_MARK, LAST_MARK), Collections.emptyList()).responses;
        assertEquals(first.size(), second.size());
        for (int i = 0; i < first.size(); i++) {
            assertEquals("record " + i, strip((ObjectNode) GoldenDay.M.readTree(first.get(i))), strip((ObjectNode) GoldenDay.M.readTree(second.get(i))));
        }
    }

    @Test
    public void a_step_just_before_the_range_keeps_its_live_id_and_is_not_sent() throws Exception {
        List<String> early = new ArrayList<>();
        for (String t : ResponseDay.tuplesInTimeOrder(true)) {
            if (GoldenDay.M.readTree(t).path("event_ts_ms").asLong() < READ_FROM + 90 * MIN) early.add(t);
        }
        String liveId = null;
        for (ObjectNode n : byEvent(live(early), null).values()) {
            if (FIC4.equals(n.path("loop_id").asText()) && n.path("window_start_ms").asLong() < EVENTS_FROM) liveId = n.path("event_id").asText();
        }
        assertNotNull("live captured FIC-404's 00:40 step", liveId);

        ResponseDay.registerHistorian(true);
        RecalcPlan p = plan(RUN_A, FIC4, FIRST_MARK, FIRST_MARK);
        RecalcWalk.Inputs in = RecalcLoopFn.inputs(p, Collections.emptyList(), new FakeHistorian(true), FIC4);
        List<CplmNormalizedSample> samples = RecalcWalk.run(p, in, (mark, kind, prior, longResult, result, emitted, assumed) -> { });
        Map<String, Boolean> seen = new LinkedHashMap<>();
        List<String> sent = new ArrayList<>();
        RecalcResponse.replay(p, FIC4, RecalcLoopFn.responsePrefix(p, new FakeHistorian(true), FIC4, in.gridSeconds), samples,
                in.profile.get(), sent::add, (event, result, emitted) -> seen.put(event.eventId, emitted));
        assertEquals("the warm-up saw the step from its start: live's id, not sent", Boolean.FALSE, seen.get(liveId));
        assertTrue("the steps in the range are sent", seen.containsValue(Boolean.TRUE));
        assertEquals(Collections.frequency(seen.values(), Boolean.TRUE), sent.size());
        for (String j : sent) assertFalse(j.contains(liveId));
    }

    /**
     * Ruling on concern 1: the replay reads the live job's longest capture (4 h, --response-warmup-ms) before read-from,
     * so a capture already open at the range start is followed from its real step to its real close - it keeps live's id
     * and is not sent (its step lies before the range), and nothing of it comes back as a second event. Without that read
     * (the control) the OP step inside the open capture becomes a fresh event in the range: one physical response stored
     * twice.
     */
    @Test
    public void capture_open_at_the_range_start_keeps_its_live_id_and_is_not_stored_twice() throws Exception {
        long readFrom = READ_FROM + 4 * HOUR, firstMark = readFrom + DAY + 45 * MIN, rangeStart = firstMark - DAY;
        Map<String, ObjectNode> live;
        try (LiveEventRig rig = new LiveEventRig(GoldenDay.SITE, BackfillBundles.KEY, Collections.emptyList())) {
            for (String t : ResponseDay.tuples808()) rig.tuple(t);
            live = byEvent(rig.responses(), null);
        }
        ObjectNode open = null, before = null;
        for (ObjectNode n : live.values()) {
            long start = n.path("window_start_ms").asLong(), end = n.path("window_end_ms").asLong();
            if (start < rangeStart && end > rangeStart) open = n;
            if (end < rangeStart) before = n;
        }
        assertNotNull("live: a capture opened 3 h before the range start and closed inside it", open);
        assertEquals(ResponseDay.FIC8_LONG_STEP, open.path("window_start_ms").asLong());
        assertNotNull("live: a capture closed before the range start", before);
        String openId = open.path("event_id").asText(), beforeId = before.path("event_id").asText();
        long openStart = open.path("window_start_ms").asLong(), openEnd = open.path("window_end_ms").asLong();
        Map<String, ObjectNode> liveInRange = new TreeMap<>(live);
        liveInRange.values().removeIf(n -> n.path("window_start_ms").asLong() < rangeStart);
        assertFalse(liveInRange.isEmpty());

        ResponseDay.register808();
        RecalcPlan p = RecalcPlan.fromArgs(ParameterTool.fromArgs(ResponseDay.args(RUN_A, ResponseDay.FIC8, readFrom, firstMark, LAST_MARK)), Collections.emptyMap());
        assertEquals("the default: the live job's longest capture", 4 * HOUR, p.responseWarmupMs);
        Replayed with = replay808(p);
        assertEquals("followed from its step: live's id, not sent", Boolean.FALSE, with.seen.get(openId));
        assertEquals("closed where live closed it", Long.valueOf(openEnd), with.ends.get(openId));
        assertEquals("closed before the range: not sent", Boolean.FALSE, with.seen.get(beforeId));
        assertEquals("sent: the events with their step in the range, live's ids", liveInRange.keySet(), with.sentIds());
        assertFalse("nothing of the open capture is sent again", with.sentStarts().stream().anyMatch(s -> s > openStart && s < openEnd));
        assertEquals("the operator reads the same warm-up", with.sentIds(), byEvent(RecalcJobRun.operator(p, Collections.emptyList()).responses, RUN_A).keySet());

        // CHG-443 strict rule (--response-closed-loop-input-tests false): the 05:00 OP step is made in AUT - controller
        // feedback, no input test - so even a replay without the warm-up stores nothing inside the span. The control runs
        // under the default rule (owner 20 Dec: the 22 Nov rule, output moves in Auto kept).
        Replayed withoutDefault = replay808(RecalcPlan.fromArgs(ParameterTool.fromArgs(ResponseDay.args(RUN_A, ResponseDay.FIC8, readFrom,
                firstMark, LAST_MARK, "--response-warmup-ms", "0", "--response-closed-loop-input-tests", "false")), Collections.emptyMap()));
        assertFalse("without the warm-up the replay never saw the step", withoutDefault.seen.containsKey(openId));
        assertFalse("CHG-443 strict rule: an AUT output move is not a test input, nothing inside the span",
                withoutDefault.sentStarts().stream().anyMatch(s -> s > openStart && s < openEnd));
        Replayed without = replay808(RecalcPlan.fromArgs(ParameterTool.fromArgs(ResponseDay.args(RUN_A, ResponseDay.FIC8, readFrom, firstMark,
                LAST_MARK, "--response-warmup-ms", "0", "--response-closed-loop-input-tests", "true")), Collections.emptyMap()));
        assertFalse("without the warm-up the replay never saw the step", without.seen.containsKey(openId));
        assertTrue("the control: a second event inside the live capture's span would be stored",
                without.sentStarts().stream().anyMatch(s -> s > openStart && s < openEnd));
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────────────────────────

    /** One replay of FIC-808 through RecalcResponse: every closed event (emitted or not, its end) and what was sent. */
    private static final class Replayed {
        final Map<String, Boolean> seen = new LinkedHashMap<>();
        final Map<String, Long> ends = new LinkedHashMap<>();
        final List<String> sent = new ArrayList<>();

        Set<String> sentIds() throws Exception {
            return byEvent(sent, RUN_A).keySet();
        }

        List<Long> sentStarts() throws Exception {
            List<Long> out = new ArrayList<>();
            for (ObjectNode n : byEvent(sent, RUN_A).values()) out.add(n.path("window_start_ms").asLong());
            return out;
        }
    }

    private static Replayed replay808(RecalcPlan p) throws Exception {
        FakeHistorian historian = new FakeHistorian(true);
        RecalcWalk.Inputs in = RecalcLoopFn.inputs(p, Collections.emptyList(), historian, ResponseDay.FIC8);
        List<CplmNormalizedSample> walked = RecalcWalk.run(p, in, (mark, kind, prior, longResult, result, emitted, assumed) -> { });
        Replayed r = new Replayed();
        RecalcResponse.replay(p, ResponseDay.FIC8, RecalcLoopFn.responsePrefix(p, historian, ResponseDay.FIC8, in.gridSeconds), walked,
                in.profile.get(), r.sent::add, (event, result, emitted) -> {
                    r.seen.put(event.eventId, emitted);
                    r.ends.put(event.eventId, result.windowEndMs);
                });
        return r;
    }

    private static List<String> live(List<String> tuples) throws Exception {
        try (LiveEventRig rig = new LiveEventRig(GoldenDay.SITE, BackfillBundles.KEY, ResponseDay.liveControl())) {
            for (String t : tuples) rig.tuple(t);
            return rig.responses();
        }
    }

    static RecalcPlan plan(String run, String loop, long firstMark, long lastMark, String... extra) {
        return RecalcPlan.fromArgs(ParameterTool.fromArgs(ResponseDay.args(run, loop, firstMark, lastMark, extra)), Collections.emptyMap());
    }

    /** event_id -> result; {@code run} non-null: every record is a recalculated one of that run (asserted). */
    static Map<String, ObjectNode> byEvent(List<String> json, String run) throws Exception {
        Map<String, ObjectNode> out = new TreeMap<>();
        for (ObjectNode n : RecalcJobRun.parsed(json)) {
            if (run != null) {
                assertEquals("BACKFILL", n.path("purpose").asText());
                assertEquals(run, n.path("analysis_run_id").asText());
            } else {
                assertEquals("LIVE", n.path("purpose").asText());
            }
            if (out.put(n.path("event_id").asText(), n) != null) fail("two results for event " + n.path("event_id").asText());
        }
        return out;
    }

    /** The events whose step lies in the recalculated range [first mark - 24 h, last mark]. */
    private static Map<String, ObjectNode> inRange(Map<String, ObjectNode> events) {
        events.values().removeIf(n -> n.path("window_start_ms").asLong() < EVENTS_FROM || n.path("window_start_ms").asLong() > LAST_MARK);
        return events;
    }

    /** capture_state|censor_reason (subgate B). */
    static String state(ObjectNode n) {
        JsonNode b = n.path("subgates").path("B").path("outputs");
        return b.path("capture_state").asText() + "|" + b.path("censor_reason").asText();
    }

    /** The result less its lineage (purpose, analysis_run_id) and the fit's wall-clock time (subgate D fit_ms). */
    static ObjectNode strip(ObjectNode n) {
        ObjectNode c = n.deepCopy();
        c.remove("purpose");
        c.remove("analysis_run_id");
        if (c.path("subgates").path("D").path("outputs").isObject()) ((ObjectNode) c.path("subgates").path("D").path("outputs")).remove("fit_ms");
        return c;
    }
}
