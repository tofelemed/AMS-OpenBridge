package com.ams.flink.cplm.backfill;

import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;

import static com.ams.flink.cplm.backfill.GoldenDay.FIC;
import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.LAST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.LIC;
import static com.ams.flink.cplm.backfill.GoldenDay.MISSING_PEER;
import static com.ams.flink.cplm.backfill.GoldenDay.PIC;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * CHG-239 (Task 3.6): each historian series is read once per job, and no result depends on the cache or the grouping.
 * Four loops: FIC-101 and PIC-202 are peers of each other (FIC-101 also lists TIC-909, which holds no data), LIC-303 lists a
 * peer outside the run (TIC-909 too), LIC-404 has no links.
 */
public class RecalcPeerReuseTest {
    private static final String RUN = "33333333-3333-3333-3333-333333333333";
    private static final String LIC4 = "LIC-404";
    private static final List<String> LOOPS = Arrays.asList(FIC, PIC, LIC, LIC4);
    private static final String[] EVIDENCE = {"--plant-time-zone", "IR", "--plant-day-start", "06:00", "--evidence-boundary-kinds", "12h,24h"};

    @Before
    public void reset() {
        FakeHistorian.reset();
        GoldenDay.registerHistorian();
        FakeHistorian.DEVICES.put(GoldenDay.device(LIC4), GoldenDay.series(LIC4));
    }

    static List<String> registry() {
        return Arrays.asList(
                GoldenDay.envelope(FIC, "cplm.loop.evidence", "{\"peers\":[\"" + PIC + "\",\"" + MISSING_PEER + "\"],\"hasPeerLinks\":true}"),
                GoldenDay.envelope(PIC, "cplm.loop.evidence", "{\"peers\":[\"" + FIC + "\"],\"hasPeerLinks\":true}"),
                GoldenDay.envelope(LIC, "cplm.loop.evidence", "{\"peers\":[\"" + MISSING_PEER + "\"],\"hasPeerLinks\":true}"));
    }

    /** No loop of the golden day runs in CAS: no System Response capture, so the G12 model fitting is skipped (fast). */
    private static final String[] NO_RESPONSES = {"--response-capture-modes", "CAS"};

    private static String[] fast(int seriesCache) {
        return args(seriesCache, NO_RESPONSES);
    }

    private static String[] args(int seriesCache, String... extra) {
        return concat(GoldenDay.args(RUN, LOOPS, false, READ_FROM, FIRST_MARK, LAST_MARK, null), EVIDENCE, extra,
                new String[]{"--series-cache", String.valueOf(seriesCache)});
    }

    private static String[] concat(String[]... parts) {
        List<String> out = new ArrayList<>();
        for (String[] p : parts) out.addAll(Arrays.asList(p));
        return out.toArray(new String[0]);
    }

    /** subgates.D.outputs.fit_ms is the G12 fit's wall-clock duration (differs between any two runs); that one key is dropped. */
    private static List<String> noTiming(List<String> in) throws Exception {
        List<String> out = new ArrayList<>();
        for (String j : in) {
            ObjectNode n = (ObjectNode) GoldenDay.M.readTree(j);
            JsonNode d = n.path("subgates").path("D").path("outputs");
            if (d instanceof ObjectNode) ((ObjectNode) d).remove("fit_ms");
            out.add(GoldenDay.M.writeValueAsString(n));
        }
        return out;
    }

    private static List<String> sorted(List<String> in) {
        List<String> out = new ArrayList<>(in);
        Collections.sort(out);
        return out;
    }

    private static void assertSameOutputs(String what, RecalcJobRun expected, RecalcJobRun actual) throws Exception {
        assertFalse(what + ": rows exist", expected.rows.isEmpty());
        assertFalse(what + ": evidence exists", expected.evidence.isEmpty());
        assertEquals(what + ": gate rows", sorted(expected.rows), sorted(actual.rows));
        assertEquals(what + ": evidence", sorted(expected.evidence), sorted(actual.evidence));
        assertEquals(what + ": responses", sorted(noTiming(expected.responses)), sorted(noTiming(actual.responses)));
        assertEquals(what + ": conditions", sorted(expected.conditions), sorted(actual.conditions));
    }

    /** loop -> how many reads of the run's range (read-from to last mark) the historian saw. */
    private static Map<String, Integer> rangeReads() {
        Map<String, Integer> out = new TreeMap<>();
        synchronized (FakeHistorian.READS) {
            for (String r : FakeHistorian.READS) {
                String[] f = r.split("\\|");
                if (Long.parseLong(f[2]) == READ_FROM && Long.parseLong(f[3]) == LAST_MARK) out.merge(f[1], 1, Integer::sum);
            }
        }
        return out;
    }

    private static int count(Map<String, Integer> reads, String loop) {
        Integer n = reads.get(loop);
        return n == null ? 0 : n;
    }

    @Test
    public void outputs_are_identical_with_the_cache_and_grouping_on_and_off() throws Exception {
        RecalcJobRun off = RecalcJobRun.job(args(0), registry());
        FakeHistorian.READS.clear();
        RecalcJobRun on = RecalcJobRun.job(args(4), registry());
        assertSameOutputs("cache 4 vs 0", off, on);
    }

    @Test
    public void each_series_is_read_once_per_job_with_the_cache_and_as_often_as_before_without() throws Exception {
        RecalcJobRun.job(fast(0), registry());
        Map<String, Integer> before = rangeReads();
        assertEquals("FIC-101: its own read and PIC-202's peer read", 2, count(before, FIC));
        assertEquals("PIC-202: its own read and FIC-101's peer read", 2, count(before, PIC));
        assertEquals("TIC-909: FIC-101's peer read and LIC-303's", 2, count(before, MISSING_PEER));
        assertEquals(1, count(before, LIC));
        assertEquals(1, count(before, LIC4));

        FakeHistorian.READS.clear();
        RecalcJobRun.job(fast(4), registry());
        Map<String, Integer> after = rangeReads();
        assertEquals("the linked pair: each series once", 1, count(after, FIC));
        assertEquals(1, count(after, PIC));
        assertEquals(1, count(after, LIC));
        assertEquals(1, count(after, LIC4));
        // TIC-909 is a peer of two loops in two components (the cache is dropped between them): never more than before
        assertTrue("TIC-909 at most as often as before", count(after, MISSING_PEER) <= count(before, MISSING_PEER));
    }

    @Test
    public void a_component_larger_than_the_bound_gives_identical_outputs_and_the_cache_stays_within_it() throws Exception {
        RecalcJobRun off = RecalcJobRun.job(fast(0), registry());
        RecalcJobRun one = RecalcJobRun.job(fast(1), registry());           // FIC-101 needs 3 series, the bound is 1
        assertSameOutputs("cache 1 vs 0", off, one);

        RecalcPlan plan = RecalcPlan.fromArgs(ParameterTool.fromArgs(fast(1)), Collections.emptyMap());
        RecalcLoopFn fn = new RecalcLoopFn(plan, registry(), new FakeHistorian(true));
        fn.open(new Configuration());
        for (String loop : plan.loopIds()) {
            fn.recalculate(loop, r -> { }, e -> { }, s -> { }, c -> { });
            assertTrue("held " + fn.cache().size(), fn.cache().size() <= 1);
        }
    }

    @Test
    public void a_loop_processed_after_its_peer_gets_what_it_gets_alone() throws Exception {
        RecalcPlan plan = RecalcPlan.fromArgs(ParameterTool.fromArgs(fast(4)), Collections.emptyMap());
        RecalcJobRun alone = new RecalcJobRun();
        RecalcLoopFn first = new RecalcLoopFn(plan, registry(), new FakeHistorian(true));
        first.open(new Configuration());
        first.recalculate(PIC, alone.rows::add, alone.evidence::add, alone.responses::add, alone.conditions::add);

        RecalcJobRun afterPeer = new RecalcJobRun();
        RecalcLoopFn second = new RecalcLoopFn(plan, registry(), new FakeHistorian(true));
        second.open(new Configuration());
        second.recalculate(FIC, r -> { }, e -> { }, s -> { }, c -> { });        // FIC-101 first: PIC-202 and TIC-909 are now held
        FakeHistorian.READS.clear();
        second.recalculate(PIC, afterPeer.rows::add, afterPeer.evidence::add, afterPeer.responses::add, afterPeer.conditions::add);
        assertEquals("PIC-202 and its peer FIC-101 came from the cache", 0, rangeReads().size());
        assertSameOutputs("PIC-202 after FIC-101 vs alone", alone, afterPeer);
    }
}
