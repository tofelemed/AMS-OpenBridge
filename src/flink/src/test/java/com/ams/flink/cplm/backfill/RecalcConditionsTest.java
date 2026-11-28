package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.LiveEventRig;
import com.ams.flink.cplm.condition.ConditionEvent;
import com.ams.flink.cplm.config.BackfillBundles;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Before;
import org.junit.Test;

import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;

import static com.ams.flink.cplm.backfill.ConditionDay.LIC7;
import static com.ams.flink.cplm.backfill.ConditionDay.LIC8;
import static com.ams.flink.cplm.backfill.GoldenDay.DAY;
import static com.ams.flink.cplm.backfill.GoldenDay.FIC;
import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.HOUR;
import static com.ams.flink.cplm.backfill.GoldenDay.LAST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.LIC;
import static com.ams.flink.cplm.backfill.GoldenDay.M;
import static com.ams.flink.cplm.backfill.GoldenDay.PIC;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * CHG-235 (Task 4.3 Part A): the condition events of a recalculation. From the walk's own replay of the live
 * {@code ConditionDetector}, the job sends each CLOSED condition ending in the recalculated range [first mark - 24 h,
 * last mark] that did not start at the loop's first replayed sample (its true start is earlier): the unchanged condition
 * record plus purpose BACKFILL and the run's analysis_run_id, identified by (loop_id, gate, kind, start_ms) exactly as the
 * detector computes it. A condition still open at the last mark is never closed and never sent.
 */
public class RecalcConditionsTest {
    private static final String RUN_A = CplmBackfillRecalcJobTest.RUN_A, RUN_B = "22222222-2222-2222-2222-222222222222";
    private static final long EVENTS_FROM = FIRST_MARK - DAY;

    @Before
    public void reset() {
        FakeHistorian.reset();
    }

    @Test
    public void condition_events_equal_live_detector_on_golden_day() throws Exception {
        Map<String, Long> firstSample = new HashMap<>();
        List<String> live;
        try (LiveEventRig rig = new LiveEventRig(GoldenDay.SITE, BackfillBundles.KEY, GoldenDay.liveControl())) {
            for (long k = 0; k <= GoldenDay.lastK(); k++) {
                for (String loop : GoldenDay.LOOPS) {
                    FakeHistorian.Point p = GoldenDay.point(loop, k);
                    if (p != null) feed(rig, GoldenDay.tuple(loop, p), firstSample);
                }
                for (String t : ConditionDay.tuples(k, false)) feed(rig, t, firstSample);
            }
            live = rig.conditions();
        }
        GoldenDay.registerHistorian();
        ConditionDay.registerHistorian();
        Map<String, ObjectNode> bounded = new TreeMap<>();
        bounded.putAll(byCondition(RecalcJobRun.job(GoldenDay.args(RUN_A, Collections.singletonList(FIC), true,
                READ_FROM, FIRST_MARK, LAST_MARK, null), GoldenDay.registry()).conditions, RUN_A));
        bounded.putAll(byCondition(RecalcJobRun.job(GoldenDay.args(RUN_B, Arrays.asList(PIC, LIC, LIC7, LIC8), false,
                READ_FROM, FIRST_MARK, LAST_MARK, null), GoldenDay.registry()).conditions, RUN_B));

        Map<String, ObjectNode> closed = byCondition(closedOnly(live), null);
        Map<String, ObjectNode> expected = new TreeMap<>(closed);
        expected.values().removeIf(n -> n.path("end_ms").asLong() < EVENTS_FROM || n.path("end_ms").asLong() > LAST_MARK
                || n.path("start_ms").asLong() == firstSample.get(n.path("loop_id").asText()));
        assertEquals("the live detector's closed conditions ending in the range, none missing, none extra", expected.keySet(), bounded.keySet());
        for (String key : expected.keySet()) {
            ObjectNode l = strip(expected.get(key)), b = strip(bounded.get(key));
            if (!l.equals(b)) fail(key + " differs:\n live=" + l + "\n recalc=" + b);
        }

        // every rule was exercised
        assertTrue(has(expected, LIC, "FREEZE", "PV_MOVED") && has(expected, LIC, "LIMIT_HIGH", "LEFT_LIMIT"));
        assertTrue(has(expected, LIC8, "LIMIT_LOW", "LEFT_LIMIT"));
        assertTrue("a hole the source had closes a condition", has(expected, LIC8, "FREEZE", "SOURCE_GAP"));
        assertTrue("started in the warm-up, ended in the range: sent", bounded.values().stream()
                .anyMatch(n -> LIC8.equals(n.path("loop_id").asText()) && n.path("start_ms").asLong() < EVENTS_FROM));
        assertTrue("live closed a freeze in the warm-up", closed.values().stream()
                .anyMatch(n -> LIC8.equals(n.path("loop_id").asText()) && n.path("end_ms").asLong() < EVENTS_FROM));
        assertFalse("ended before the range: not sent", bounded.values().stream().anyMatch(n -> n.path("end_ms").asLong() < EVENTS_FROM));
        String truncated = LIC7 + "|G11|FREEZE|" + ConditionDay.LIC7_FROM;
        assertTrue("live closed the freeze that began at LIC-707's first sample", closed.containsKey(truncated));
        assertFalse("its true start is earlier: not sent", bounded.containsKey(truncated));
        long openFrom = READ_FROM + 29 * HOUR + 30 * 60_000L;
        assertTrue("live opened the freeze at 29:30", live.stream().anyMatch(j -> j.contains("\"loop_id\":\"" + LIC8 + "\"") && j.contains("\"state\":\"OPEN\"")
                && start(j) >= openFrom));
        assertFalse("still open at the last mark: never closed, never sent", bounded.values().stream()
                .anyMatch(n -> n.path("start_ms").asLong() >= openFrom));
    }

    @Test
    public void condition_events_of_gap_emitted_with_deterministic_ids() throws Exception {
        // live saw LIC-707's freeze with a hole in it: closed SOURCE_GAP at the hole, restarted after it
        List<String> live;
        try (LiveEventRig rig = new LiveEventRig(GoldenDay.SITE, BackfillBundles.KEY, Collections.emptyList())) {
            for (long k = 0; k <= GoldenDay.lastK(); k++) for (String t : ConditionDay.tuples(k, true)) rig.tuple(t);
            live = closedOnly(rig.conditions());
        }
        ObjectNode cut = null, restart = null;
        for (ObjectNode n : byCondition(live, null).values()) {
            if (!LIC7.equals(n.path("loop_id").asText()) || n.path("start_ms").asLong() < READ_FROM + 5 * HOUR) continue;
            if ("SOURCE_GAP".equals(n.path("close_reason").asText())) cut = n; else if (cut != null && restart == null) restart = n;
        }
        assertNotNull("live closed the freeze at the hole", cut);
        assertNotNull("and restarted it after the hole", restart);

        // the backfill loaded the hole: one freeze, the live identity, complete
        ConditionDay.registerHistorian();
        RecalcPlan p = CplmBackfillRecalcJobTest.plan(Collections.singletonList(LIC7), READ_FROM, FIRST_MARK, LAST_MARK, null);
        List<String> first = RecalcJobRun.operator(p, Collections.emptyList()).conditions;
        Map<String, ObjectNode> bounded = byCondition(first, RUN_A);
        String id = key(cut);
        assertTrue("the same freeze, the same identity (loop, gate, kind, start_ms)", bounded.containsKey(id));
        assertEquals("PV_MOVED", bounded.get(id).path("close_reason").asText());
        assertEquals("it lasts to where live's restart ended", restart.path("end_ms").asLong(), bounded.get(id).path("end_ms").asLong());
        assertFalse("no restart: there was no hole", bounded.containsKey(key(restart)));

        List<String> second = RecalcJobRun.operator(p, Collections.emptyList()).conditions;
        assertEquals("a re-run sends the same records", first, second);
    }

    @Test
    public void only_closed_conditions_ending_in_the_range_are_sent() throws Exception {
        RecalcPlan p = CplmBackfillRecalcJobTest.plan(Collections.singletonList(LIC), READ_FROM, FIRST_MARK, LAST_MARK, null);
        long first = READ_FROM + 10_000L;
        assertTrue(RecalcConditions.emits(p, closed(first + 60_000L, EVENTS_FROM), first));
        assertTrue(RecalcConditions.emits(p, closed(first + 60_000L, LAST_MARK), first));
        assertTrue("started before the range, ended in it", RecalcConditions.emits(p, closed(first + 60_000L, EVENTS_FROM + 1), first));
        assertFalse("ended before the range", RecalcConditions.emits(p, closed(first + 60_000L, EVENTS_FROM - 1), first));
        assertFalse("after the last mark", RecalcConditions.emits(p, closed(LAST_MARK - 60_000L, LAST_MARK + 1), first));
        assertFalse("started at the first replayed sample", RecalcConditions.emits(p, closed(first, EVENTS_FROM + HOUR), first));
        for (String state : new String[]{"OPEN", "UPDATE"}) {
            ConditionEvent e = closed(first + 60_000L, EVENTS_FROM + HOUR);
            e.state = state;
            assertFalse(state, RecalcConditions.emits(p, e, first));
        }
        ConditionEvent e = closed(first + 60_000L, EVENTS_FROM + HOUR);
        ObjectNode sent = (ObjectNode) M.readTree(RecalcConditions.json(e, RUN_A));
        assertEquals("BACKFILL", sent.path("purpose").asText());
        assertEquals(RUN_A, sent.path("analysis_run_id").asText());
        sent.remove(Arrays.asList("purpose", "analysis_run_id"));
        assertEquals("otherwise the unchanged condition record", M.readTree(e.toJson()), sent);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────────────────────────

    private static void feed(LiveEventRig rig, String tuple, Map<String, Long> firstSample) throws Exception {
        ObjectNode n = (ObjectNode) M.readTree(tuple);
        firstSample.putIfAbsent(n.path("loop_id").asText(), n.path("event_ts_ms").asLong());
        rig.tuple(tuple);
    }

    private static ConditionEvent closed(long startMs, long endMs) {
        ConditionEvent e = new ConditionEvent();
        e.loopId = LIC;
        e.gate = "G11";
        e.kind = "FREEZE";
        e.state = "CLOSED";
        e.startMs = startMs;
        e.lastMs = endMs - 10_000L;
        e.endMs = endMs;
        e.durationS = (endMs - startMs) / 1000.0;
        e.closeReason = "PV_MOVED";
        e.emittedAtMs = endMs;
        return e;
    }

    private static List<String> closedOnly(List<String> records) {
        List<String> out = new java.util.ArrayList<>();
        for (String j : records) if (j.contains("\"state\":\"CLOSED\"")) out.add(j);
        return out;
    }

    private static long start(String json) {
        try {
            return M.readTree(json).path("start_ms").asLong();
        } catch (java.io.IOException e) {
            throw new IllegalStateException(e);
        }
    }

    private static String key(ObjectNode n) {
        return n.path("loop_id").asText() + "|" + n.path("gate").asText() + "|" + n.path("kind").asText() + "|" + n.path("start_ms").asLong();
    }

    /** identity -> record; {@code run} non-null: every record is a recalculated CLOSED one of that run (asserted). */
    private static Map<String, ObjectNode> byCondition(List<String> json, String run) throws Exception {
        Map<String, ObjectNode> out = new TreeMap<>();
        for (ObjectNode n : RecalcJobRun.parsed(json)) {
            if (run != null) {
                assertEquals("BACKFILL", n.path("purpose").asText());
                assertEquals(run, n.path("analysis_run_id").asText());
                assertEquals("only CLOSED records", "CLOSED", n.path("state").asText());
            } else {
                assertTrue("a live record has no purpose", n.path("purpose").isMissingNode());
            }
            if (out.put(key(n), n) != null) fail("two records for " + key(n));
        }
        return out;
    }

    private static boolean has(Map<String, ObjectNode> conditions, String loop, String kind, String reason) {
        return conditions.values().stream().anyMatch(n -> loop.equals(n.path("loop_id").asText()) && kind.equals(n.path("kind").asText())
                && reason.equals(n.path("close_reason").asText()));
    }

    private static ObjectNode strip(ObjectNode n) {
        ObjectNode c = n.deepCopy();
        c.remove(Arrays.asList("purpose", "analysis_run_id"));
        return c;
    }
}
