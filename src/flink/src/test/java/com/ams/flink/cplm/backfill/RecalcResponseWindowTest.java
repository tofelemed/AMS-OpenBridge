package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmNormalizedSample;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;

import static com.ams.flink.cplm.backfill.GoldenDay.DAY;
import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.HOUR;
import static com.ams.flink.cplm.backfill.GoldenDay.LAST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static com.ams.flink.cplm.backfill.ResponseDay.FIC4;
import static com.ams.flink.cplm.backfill.ResponseDay.HOLE_FROM;
import static com.ams.flink.cplm.backfill.ResponseDay.HOLE_TO;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * CHG-239 (Task 3.7, option A): with the backfill run's loaded range (--gap-from-ms / --gap-to-ms) the System Response
 * replay sends only the events whose step lies in W = [gap from - M, gap to + M] ∩ [first mark - 24 h, last mark] (M = the
 * response warm-up, the live job's longest capture), plus the first event after W that leaves a holdout (its model check's
 * reference may now be an event of the gap; ruling on concern b), and fits only those - each the full replay's record, id
 * and JSON. The capture still runs over the whole stream (variant b): an event's model check uses the loop's previous usable
 * event, which may lie before W, and the capture's own state (open event, tuning history) reaches back further still. The
 * golden day is ResponseDay with its 2 h hole loaded - the gap a backfill fills.
 */
public class RecalcResponseWindowTest {
    private static final String RUN = RecalcResponseTest.RUN_A;
    private static final long M = 4 * HOUR;                       // the default response warm-up: the live job's longest capture
    private static final long EVENTS_FROM = FIRST_MARK - DAY;
    private static final String[] GAP = gap(HOLE_FROM, HOLE_TO);
    /** The G12 fit budget is wall-clock (20 s): on a busy PC one run's fit can overrun where the other's did not. */
    private static final String[] NO_FIT_BUDGET = {"--g12-fit-budget-ms", "600000"};
    private static final long W_FROM = HOLE_FROM - M, W_TO = HOLE_TO + M;

    @Before
    public void reset() {
        FakeHistorian.reset();
        ResponseDay.registerHistorian(false);
    }

    @Test
    public void the_window_is_the_gap_plus_the_longest_capture_inside_the_range() {
        RecalcPlan none = plan();
        assertFalse(none.gapGiven);
        assertEquals("no gap: the recalculated range, as before", EVENTS_FROM, none.responseEventsFromMs());
        assertEquals(LAST_MARK, none.responseEventsToMs());

        RecalcPlan p = plan(GAP);
        assertTrue(p.gapGiven);
        assertEquals(HOLE_FROM, p.gapFromMs);
        assertEquals(HOLE_TO, p.gapToMs);
        assertEquals(W_FROM, p.responseEventsFromMs());
        assertEquals(W_TO, p.responseEventsToMs());
        assertTrue(RecalcResponse.emits(p, W_FROM));
        assertTrue(RecalcResponse.emits(p, W_TO));
        assertFalse(RecalcResponse.emits(p, W_FROM - 1));
        assertFalse(RecalcResponse.emits(p, W_TO + 1));

        RecalcPlan early = plan(gap(READ_FROM + HOUR, READ_FROM + 2 * HOUR));
        assertEquals("clipped by the range start", EVENTS_FROM, early.responseEventsFromMs());
        assertEquals(READ_FROM + 6 * HOUR, early.responseEventsToMs());
        RecalcPlan late = plan(gap(LAST_MARK - HOUR, LAST_MARK));
        assertEquals(LAST_MARK - 5 * HOUR, late.responseEventsFromMs());
        assertEquals("clipped by the last mark", LAST_MARK, late.responseEventsToMs());
        RecalcPlan wide = plan(concat(GAP, "--response-warmup-ms", String.valueOf(6 * HOUR)));
        assertEquals("a longer warm-up widens W with it", HOLE_FROM - 6 * HOUR, wide.responseEventsFromMs());
        assertEquals(HOLE_TO + 6 * HOUR, wide.responseEventsToMs());
    }

    @Test
    public void the_gap_arguments_come_together_or_not_at_all() {
        refused("only --gap-from-ms", "--gap-to-ms is missing", "--gap-from-ms", String.valueOf(HOLE_FROM));
        refused("only --gap-to-ms", "--gap-from-ms is missing", "--gap-to-ms", String.valueOf(HOLE_TO));
        refused("to before from", "is before --gap-from-ms", gap(HOLE_TO, HOLE_FROM));
        refused("not a number", "whole number", "--gap-from-ms", "10:45", "--gap-to-ms", String.valueOf(HOLE_TO));
    }

    @Test
    public void every_event_sent_with_the_gap_is_the_full_replays_record_for_record() throws Exception {
        List<String> firstOfW = new ArrayList<>();
        for (String loop : ResponseDay.LOOPS) {                       // cplm-api's two segments: FIC-404 under its bundle, FIC-606 under none
            Map<String, ObjectNode> full = RecalcResponseTest.byEvent(RecalcJobRun.job(ResponseDay.args(RUN, loop, FIRST_MARK, LAST_MARK,
                    NO_FIT_BUDGET), Collections.emptyList()).responses, RUN);
            Map<String, ObjectNode> windowed = RecalcResponseTest.byEvent(RecalcJobRun.job(ResponseDay.args(RUN, loop, FIRST_MARK, LAST_MARK,
                    concat(GAP, NO_FIT_BUDGET)), Collections.emptyList()).responses, RUN);
            Map<String, ObjectNode> fullInW = new TreeMap<>(full);
            fullInW.values().removeIf(n -> !inW(n));
            assertFalse(loop + ": W holds events", fullInW.isEmpty());
            // after W, in step order: the first event that leaves a holdout (not censored, applied input known), then the next
            List<ObjectNode> after = byStep(full.values());
            after.removeIf(n -> n.path("window_start_ms").asLong() <= W_TO);
            int f = 0;
            while (f < after.size() && !usable(after.get(f))) f++;
            assertTrue(loop + ": a usable event after W and one after it: " + after.size(), f + 1 < after.size());
            ObjectNode firstAfter = after.get(f), next = after.get(f + 1);
            for (int i = 0; i < f; i++) assertTrue(loop + ": only censored events before it", censored(after.get(i)));
            Map<String, ObjectNode> expected = new TreeMap<>(fullInW);
            expected.put(firstAfter.path("event_id").asText(), firstAfter);
            assertEquals(loop + ": the full replay's events in W and the first usable one after it, none missing, none extra",
                    expected.keySet(), windowed.keySet());
            assertFalse(loop + ": the event after it is not sent", windowed.containsKey(next.path("event_id").asText()));
            ObjectNode first = null;
            for (String id : expected.keySet()) {
                ObjectNode a = noTiming(expected.get(id)), b = noTiming(windowed.get(id));
                if (!a.equals(b)) fail(loop + " " + id + " differs:\n full=" + a + "\n windowed=" + b);
                if (inW(b) && (first == null || b.path("window_start_ms").asLong() < first.path("window_start_ms").asLong())) first = b;
            }
            firstOfW.add(loop + ":" + first.path("subgates").path("E").path("state").asText());
        }
        // the history the replay must carry: W's first event is checked against the loop's previous event, which lies before W
        assertTrue("W's first event validated against an event before W: " + firstOfW,
                firstOfW.contains(FIC4 + ":EVALUATED") || firstOfW.contains(ResponseDay.FIC6 + ":EVALUATED"));
    }

    @Test
    public void no_event_outside_the_window_is_sent_and_the_warm_up_is_still_read() throws Exception {
        long gapFrom = READ_FROM + HOUR, gapTo = READ_FROM + 2 * HOUR;          // W = [00:45, 06:00], clipped by the range start
        List<String> sent = RecalcJobRun.operator(plan(gap(gapFrom, gapTo)), Collections.emptyList()).responses;
        List<ObjectNode> afterW = new ArrayList<>();
        for (ObjectNode n : RecalcJobRun.parsed(sent)) {
            long t0 = n.path("window_start_ms").asLong();
            assertTrue(n.path("event_id").asText() + " at " + t0 + " is not before W", t0 >= EVENTS_FROM);
            if (t0 > gapTo + M) afterW.add(n);
        }
        assertTrue("W holds events", sent.size() > afterW.size());
        assertEquals("after W only the first usable event (FIC-404's 08:10 step): " + afterW, 1, afterW.size());
        assertTrue("it leaves a holdout", usable(afterW.get(0)));
        // variant (b): the capture runs over the stream the full replay reads, the response warm-up before read-from included
        String warmup = "|" + FIC4 + "|" + (READ_FROM - M) + "|" + READ_FROM + "|";
        synchronized (FakeHistorian.READS) {
            assertTrue("the response warm-up read: " + FakeHistorian.READS, FakeHistorian.READS.stream().anyMatch(r -> r.contains(warmup)));
        }
    }

    @Test
    public void the_gap_fits_only_the_events_it_sends_and_the_capture_closes_the_same_events() throws Exception {
        List<String> fullClosed = new ArrayList<>(), windowedClosed = new ArrayList<>();
        int[] wCount = {0};
        RecalcResponse.Counts full = replay(plan(), fullClosed, (event, result, emitted) -> {
            if (event.t0Ms >= W_FROM && event.t0Ms <= W_TO) wCount[0]++;
        });
        RecalcResponse.Counts windowed = replay(plan(GAP), windowedClosed);
        assertEquals("the capture ran over the same stream: the same events closed", fullClosed, windowedClosed);
        assertEquals(full.closed, windowed.closed);
        assertEquals("with the gap only the events it sends are fitted", windowed.sent, windowed.evaluated);
        assertEquals("fitted: the events of W and the first usable one after it", wCount[0] + 1, windowed.evaluated);
        assertTrue("fewer fits on the golden day: " + windowed.evaluated + " < " + full.evaluated, windowed.evaluated < full.evaluated);
        assertTrue("W still holds fits", windowed.evaluated > 0);
    }

    @Test
    public void without_the_gap_arguments_every_closed_event_is_fitted_and_the_range_is_sent_as_before() throws Exception {
        // RecalcResponseTest (run with this class) pins this output against the live Response operator; here: the work is today's
        RecalcPlan p = plan();
        List<String> wrong = new ArrayList<>();
        RecalcResponse.Counts c = replay(p, new ArrayList<>(), (event, result, emitted) -> {
            boolean inRange = event.t0Ms >= EVENTS_FROM && event.t0Ms <= LAST_MARK;
            if (result == null || emitted != inRange) wrong.add(event.eventId + " evaluated=" + (result != null) + " sent=" + emitted);
        });
        assertEquals("every closed event fitted, those in the range sent: " + wrong, Collections.emptyList(), wrong);
        assertEquals(c.closed, c.evaluated);
        assertTrue("the warm-up closed events it does not send (00:40): " + c.sent + " < " + c.closed, c.sent < c.closed);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────────────────────────

    static String[] gap(long from, long to) {
        return new String[]{"--gap-from-ms", String.valueOf(from), "--gap-to-ms", String.valueOf(to)};
    }

    private static String[] concat(String[] head, String... tail) {
        List<String> out = new ArrayList<>(Arrays.asList(head));
        out.addAll(Arrays.asList(tail));
        return out.toArray(new String[0]);
    }

    private static RecalcPlan plan(String... extra) {
        return RecalcResponseTest.plan(RUN, FIC4, FIRST_MARK, LAST_MARK, extra);
    }

    private static boolean inW(ObjectNode n) {
        long t0 = n.path("window_start_ms").asLong();
        return t0 >= W_FROM && t0 <= W_TO;
    }

    /** The capture ended CENSORED or REJECTED (subgate B). */
    private static boolean censored(ObjectNode n) {
        String state = n.path("subgates").path("B").path("outputs").path("capture_state").asText();
        return "CENSORED".equals(state) || "REJECTED".equals(state);
    }

    /** It leaves a holdout: not censored and its applied input known (subgate A) - ResponseEvaluator.holdoutCandidate. */
    private static boolean usable(ObjectNode n) {
        return !censored(n) && n.path("subgates").path("A").path("outputs").path("u_applied_available").asBoolean(false);
    }

    private static List<ObjectNode> byStep(java.util.Collection<ObjectNode> events) {
        List<ObjectNode> out = new ArrayList<>(events);
        out.sort(java.util.Comparator.comparingLong((ObjectNode n) -> n.path("window_start_ms").asLong()));
        return out;
    }

    private static void refused(String what, String mentions, String... extra) {
        try {
            plan(extra);
            fail(what + ": accepted");
        } catch (IllegalArgumentException e) {
            assertTrue(what + ": " + e.getMessage(), e.getMessage().contains(mentions));
        }
    }

    /** subgates.D.outputs.fit_ms is the G12 fit's wall-clock duration (differs between any two runs); that one key is dropped. */
    private static ObjectNode noTiming(ObjectNode n) {
        ObjectNode c = n.deepCopy();
        if (c.path("subgates").path("D").path("outputs").isObject()) ((ObjectNode) c.path("subgates").path("D").path("outputs")).remove("fit_ms");
        return c;
    }

    /**
     * FIC-404's response replay as RecalcLoopFn runs it (walk, warm-up read, replay); each closed event id to {@code closed}.
     * This form is for a run with the gap: an event is fitted exactly when it is sent.
     */
    private static RecalcResponse.Counts replay(RecalcPlan p, List<String> closed) throws Exception {
        return replay(p, closed, (event, result, emitted) -> assertEquals(event.eventId + ": fitted exactly when sent", emitted, result != null));
    }

    private static RecalcResponse.Counts replay(RecalcPlan p, List<String> closed, RecalcResponse.Seen check) throws Exception {
        FakeHistorian historian = new FakeHistorian(true);
        RecalcWalk.Inputs in = RecalcLoopFn.inputs(p, Collections.emptyList(), historian, FIC4);
        List<CplmNormalizedSample> walked = RecalcWalk.run(p, in, (mark, kind, prior, longResult, result, emitted, assumed) -> { });
        return RecalcResponse.replay(p, FIC4, RecalcLoopFn.responsePrefix(p, historian, FIC4, in.gridSeconds), walked, in.profile.get(),
                json -> { }, (event, result, emitted) -> {
                    closed.add(event.eventId);
                    check.event(event, result, emitted);
                });
    }
}
