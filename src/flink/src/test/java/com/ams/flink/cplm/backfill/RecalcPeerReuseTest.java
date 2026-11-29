package com.ams.flink.cplm.backfill;

import org.apache.flink.api.common.functions.RichMapFunction;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.util.CloseableIterator;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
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

    /**
     * The G12 fit budget is wall-clock (20 s by default): on a busy PC one run's fit can overrun where the other's did not
     * (BUDGET_EXCEEDED, seen in the 3.7 run on 1 of 2,112 records). The equality runs lift it out of reach.
     */
    private static final String[] NO_FIT_BUDGET = {"--g12-fit-budget-ms", "600000"};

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
        RecalcJobRun off = RecalcJobRun.job(args(0, NO_FIT_BUDGET), registry());
        FakeHistorian.READS.clear();
        RecalcJobRun on = RecalcJobRun.job(args(4, NO_FIT_BUDGET), registry());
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

    // ── CHG-239 (3.6 review, Important 1): deterministic, balanced routing of the components ──────────────────────────

    @Test
    public void components_are_numbered_largest_first_ties_by_smallest_loop_id() {
        Map<String, String> componentOf = new HashMap<>();
        for (String[] e : new String[][]{{"B", "B"}, {"Z", "B"}, {"C", "C"}, {"A", "A"}, {"D", "D"}, {"F", "D"}, {"E", "D"}}) {
            componentOf.put(e[0], e[1]);
        }
        assertEquals(Arrays.asList("D", "E", "F", "B", "Z", "A", "C"), RecalcGrouping.ordered(componentOf));
        Map<String, Integer> n = RecalcGrouping.numbers(componentOf);
        for (String loop : Arrays.asList("D", "E", "F")) assertEquals(Integer.valueOf(0), n.get(loop));
        for (String loop : Arrays.asList("B", "Z")) assertEquals(Integer.valueOf(1), n.get(loop));
        assertEquals(Integer.valueOf(2), n.get("A"));
        assertEquals(Integer.valueOf(3), n.get("C"));
    }

    @Test
    public void unlinked_loops_spread_evenly_over_the_subtasks() throws Exception {
        Map<Integer, List<String>> r = routing(manyLoops(20), Collections.emptyList());
        assertEquals("two subtasks: " + r, 2, r.size());
        assertEquals("10 / 10: " + r, 10, r.get(0).size());
        assertEquals("10 / 10: " + r, 10, r.get(1).size());
        HashSet<String> all = new HashSet<>(r.get(0));
        all.addAll(r.get(1));
        assertEquals("every loop once", new HashSet<>(manyLoops(20)), all);
    }

    @Test
    public void a_linked_pair_stays_on_one_subtask_back_to_back() throws Exception {
        List<String> loops = manyLoops(20);
        String a = loops.get(3), b = loops.get(17);
        List<String> registry = Collections.singletonList(
                GoldenDay.envelope(a, "cplm.loop.evidence", "{\"peers\":[\"" + b + "\"],\"hasPeerLinks\":true}"));
        Map<Integer, List<String>> r = routing(loops, registry);
        // 19 components, the pair (the largest) numbered 0: subtask 0 takes components 0, 2, ..., 18, subtask 1 the odd ones
        assertTrue("the pair on subtask 0: " + r, r.get(0).contains(a) && r.get(0).contains(b));
        assertEquals("back to back: " + r.get(0), 1, Math.abs(r.get(0).indexOf(a) - r.get(0).indexOf(b)));
        assertEquals("10 components (11 loops) / 9: " + r, 11, r.get(0).size());
        assertEquals(9, r.get(1).size());
    }

    private static List<String> manyLoops(int n) {
        List<String> out = new ArrayList<>();
        for (int i = 0; i < n; i++) out.add(String.format("LIC-5%02d", i));
        return out;
    }

    /** subtask -> the loops it received, in arrival order: the real BATCH graph's routing (series cache on), no recalculation. */
    private static Map<Integer, List<String>> routing(List<String> loops, List<String> registry) throws Exception {
        RecalcPlan p = RecalcPlan.fromArgs(ParameterTool.fromArgs(concat(GoldenDay.args(RUN, loops, false, READ_FROM, FIRST_MARK, LAST_MARK, null),
                new String[]{"--series-cache", "4"})), Collections.emptyMap());
        assertEquals(2, p.parallelism);
        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        // as build() sets it on the recalculation: else the adaptive batch scheduler runs this map on one subtask
        DataStream<String> tagged = CplmBackfillRecalcJob.loops(env, p, registry).map(new Arrival()).returns(Types.STRING)
                .setParallelism(p.parallelism);
        Map<Integer, TreeMap<Integer, String>> bySubtask = new TreeMap<>();
        try (CloseableIterator<String> it = tagged.executeAndCollect()) {
            while (it.hasNext()) {
                String[] f = it.next().split("\\|");
                bySubtask.computeIfAbsent(Integer.parseInt(f[0]), k -> new TreeMap<>()).put(Integer.parseInt(f[1]), f[2]);
            }
        }
        Map<Integer, List<String>> out = new TreeMap<>();
        for (Map.Entry<Integer, TreeMap<Integer, String>> e : bySubtask.entrySet()) out.put(e.getKey(), new ArrayList<>(e.getValue().values()));
        return out;
    }

    /** subtask index | arrival number on that subtask | loop. */
    private static final class Arrival extends RichMapFunction<String, String> {
        private static final long serialVersionUID = 1L;
        private transient int seq;

        @Override
        public String map(String loop) {
            return getRuntimeContext().getIndexOfThisSubtask() + "|" + (seq++) + "|" + loop;
        }
    }
}
