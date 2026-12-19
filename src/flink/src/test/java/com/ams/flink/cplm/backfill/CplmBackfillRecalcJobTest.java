package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.LivePathRig;
import com.ams.flink.cplm.config.BackfillBundles;
import com.ams.flink.cplm.replay.IotDbLoopReader;
import org.apache.flink.api.common.RuntimeExecutionMode;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.configuration.ExecutionOptions;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.util.CloseableIterator;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;

import static com.ams.flink.cplm.backfill.GoldenDay.DAY;
import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.HOUR;
import static com.ams.flink.cplm.backfill.GoldenDay.LAST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.M;
import static com.ams.flink.cplm.backfill.GoldenDay.MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * CHG-232 (Task 3.2): the bounded recalculation job. The acceptance test runs a synthetic day through the LIVE path
 * (every live operator in a harness, {@link LivePathRig}) and through this job (a real BATCH run, cplm-api's arguments,
 * the historian behind the real {@link IotDbLoopReader}), and requires the two to agree on every window end after the
 * warm-up. The other tests pin what the bounded job does on its own: real counts across a hole, target marks only,
 * warm-up marks feeding the history, the live 15-minute grid, quality, and the row limit.
 */
public class CplmBackfillRecalcJobTest {
    static final String RUN_A = "11111111-1111-1111-1111-111111111111";
    private static final String RUN_B = "22222222-2222-2222-2222-222222222222";
    /** Fields that legitimately differ between a live row and its recalculation (the run's lineage, the fan-out's counter). */
    private static final Set<String> LINEAGE = new HashSet<>(Arrays.asList("purpose", "analysis_run_id", "calculation_source", "relationship_revision"));

    @Before
    public void reset() {
        FakeHistorian.reset();
    }

    // ── the acceptance test ──────────────────────────────────────────────────────────────────────────────────────────

    @Test
    public void golden_day_recalc_equals_live_rows() throws Exception {
        List<String> live;
        try (LivePathRig rig = new LivePathRig(GoldenDay.SITE, BackfillBundles.KEY, GoldenDay.liveControl())) {
            for (String tuple : GoldenDay.tuplesInTimeOrder()) rig.tuple(tuple);
            rig.clock(LAST_MARK);
            live = rig.verdicts();
        }
        // cplm-api's plan: FIC-101 runs under its LOOP bundle, the two others under none - two segments, two submissions
        GoldenDay.registerHistorian();
        List<String> bounded = new ArrayList<>(runJob(GoldenDay.args(RUN_A, Collections.singletonList(GoldenDay.FIC), true,
                GoldenDay.RECALC_READ_FROM, FIRST_MARK, LAST_MARK, null)));
        bounded.addAll(runJob(GoldenDay.args(RUN_B, Arrays.asList(GoldenDay.PIC, GoldenDay.LIC), false,
                GoldenDay.RECALC_READ_FROM, FIRST_MARK, LAST_MARK, null)));

        Map<String, ObjectNode> liveRows = byWindow(live, true);
        Map<String, ObjectNode> boundedRows = byWindow(bounded, false);
        int marks = (int) ((LAST_MARK - FIRST_MARK) / MARK) + 1;
        assertEquals("every live window after the warm-up: 3 loops x 2 kinds x " + marks + " marks", 3 * 2 * marks, liveRows.size());
        assertEquals("the same windows, none missing, none extra", liveRows.keySet(), boundedRows.keySet());
        for (String key : liveRows.keySet()) {
            ObjectNode b = boundedRows.get(key);
            assertEquals(key, "BACKFILL", b.path("purpose").asText());
            assertEquals(key, "flink", b.path("calculation_source").asText());
            assertEquals(key, key.startsWith(GoldenDay.FIC) ? RUN_A : RUN_B, b.path("analysis_run_id").asText());
            ObjectNode l = strip(liveRows.get(key));
            ObjectNode r = strip(b);
            if (!l.equals(r)) fail(key + " differs: " + diff(l, r));
        }

        // the day really exercised the paths: a hole, the bundle, manual mode, peers, conditions, bad quality
        ObjectNode fic24 = liveRows.get(GoldenDay.FIC + "|24h|" + FIRST_MARK);
        assertEquals("the hole is in FIC-101's 24 h window", 8640 - 720, fic24.path("sample_count").asInt());
        assertEquals("G0 WARN at 0.917 coverage exists only under the bundle (G0.coverage_min 0.90)", "WARN", fic24.path("gate0_status").asText());
        assertFalse(fic24.path("diagnosis").asText().equals("INSUFFICIENT_DATA"));
        assertEquals(BackfillBundles.hash(GoldenDay.FIC_BUNDLE), fic24.path("bundle_hash").asText());
        assertEquals("FIC-101's 12 h window across the hole stays incomplete", "INSUFFICIENT_DATA",
                liveRows.get(GoldenDay.FIC + "|12h|" + FIRST_MARK).path("diagnosis").asText());
        assertTrue("G13 saw the peer's samples", fic24.toString().contains(GoldenDay.PIC));
        assertTrue("manual mode reached G1", liveRows.values().stream().anyMatch(n -> n.path("loop_id").asText().equals(GoldenDay.PIC)
                && !"PASS".equals(n.path("gate1_status").asText())));
        assertTrue("an open fast-path condition reached fusion", liveRows.values().stream()
                .anyMatch(n -> n.path("open_conditions").path("has_open_freeze").asBoolean() || n.path("open_conditions").path("has_open_limit").asBoolean()));
        assertTrue("bad quality reached G0", liveRows.values().stream().anyMatch(n -> n.path("bad_quality_pct").asDouble() > 0.05));
        Set<String> diagnoses = new HashSet<>(), families = new HashSet<>();
        for (ObjectNode n : liveRows.values()) {
            diagnoses.add(n.path("diagnosis").asText());
            if (!"NONE".equals(n.path("selected_family").asText())) families.add(n.path("selected_family").asText());
        }
        assertTrue("several diagnoses: " + diagnoses, diagnoses.size() >= 2);
        assertTrue("more than one family (oscillation on FIC-101, effort on PIC-202): " + families, families.size() >= 2);
        assertEquals("FIC-101's asset-keyed override was resolved (through its asset id)", "OVERRIDE", fic24.path("profile_source").asText());
        assertFalse("no asset, no override", "OVERRIDE".equals(liveRows.get(GoldenDay.LIC + "|24h|" + FIRST_MARK).path("profile_source").asText()));
    }

    /** Fix round 1 (a): the registry's asset id rides the loop's samples exactly where the live tuples carry asset_uuid. */
    @Test
    public void the_asset_id_rides_the_samples_as_live() throws Exception {
        GoldenDay.registerHistorian();
        RecalcPlan p = plan(Arrays.asList(GoldenDay.FIC, GoldenDay.LIC), READ_FROM, FIRST_MARK, FIRST_MARK, null);
        for (String loop : p.loopIds()) {
            RecalcWalk.Inputs in = RecalcLoopFn.inputs(p, GoldenDay.registry(), new FakeHistorian(true), loop);
            RecalcWalk.run(p, in, (mark, kind, prior, longResult, result, emitted, assumed) -> { });
            String expected = GoldenDay.FIC.equals(loop) ? GoldenDay.FIC_ASSET : null;
            assertFalse(in.own.isEmpty());
            for (CplmNormalizedSample s : in.own) assertEquals(loop, expected, s.assetUuid);
        }
    }

    // ── the bounded job on its own ───────────────────────────────────────────────────────────────────────────────────

    @Test
    public void no_value_held_across_hole() throws Exception {
        FakeHistorian.DEVICES.put(GoldenDay.device("L1"), simple("L1", 20, 22, "GOOD"));
        List<ObjectNode> rows = recalc(plan(Collections.singletonList("L1"), READ_FROM, FIRST_MARK, FIRST_MARK, null), new FakeHistorian(true));
        ObjectNode w24 = row(rows, "L1", "24h", FIRST_MARK);
        assertEquals("the real count: 24 h less the 2 h hole, nothing held across it", 8640 - 720, w24.path("sample_count").asInt());
        assertEquals("the declared grid (10 s), not the 11 s median of the jittered stamps", 8640, w24.path("expected_sample_count").asInt());
        assertTrue(w24.path("completeness").asDouble() < 0.95);
        assertEquals("FAIL", w24.path("gate0_status").asText());
        assertEquals("INSUFFICIENT_DATA", w24.path("diagnosis").asText());
        assertEquals("INSUFFICIENT_DATA", row(rows, "L1", "12h", FIRST_MARK).path("diagnosis").asText());
    }

    @Test
    public void only_target_marks_emitted_in_fill_gaps_mode() throws Exception {
        FakeHistorian.DEVICES.put(GoldenDay.device("L1"), simple("L1", -1, -1, "GOOD"));
        FakeHistorian.DEVICES.put(GoldenDay.device("L2"), simple("L2", -1, -1, "GOOD"));
        // a 4h range (no fusion job fuses 4h) is ignored and logged, never a failure
        String targets = "[{\"loop_id\":\"L1\",\"window_kind\":\"24h\",\"from_ms\":" + (FIRST_MARK + MARK) + ",\"to_ms\":" + (FIRST_MARK + 2 * MARK) + "},"
                + "{\"loop_id\":\"L2\",\"window_kind\":\"4h\",\"from_ms\":" + FIRST_MARK + ",\"to_ms\":" + (FIRST_MARK + 4 * MARK) + "}]";
        RecalcPlan p = plan(Arrays.asList("L1", "L2"), READ_FROM, FIRST_MARK, FIRST_MARK + 4 * MARK, targets);
        assertEquals(Collections.singleton("4h"), p.ignoredTargetKinds());
        assertFalse(p.emits("L2", "4h", FIRST_MARK));
        List<ObjectNode> rows = recalc(p, new FakeHistorian(true));
        Set<String> got = new HashSet<>();
        for (ObjectNode n : rows) got.add(n.path("loop_id").asText() + "|" + n.path("window_kind").asText() + "|" + n.path("windowEndMs").asLong());
        assertEquals(new HashSet<>(Arrays.asList("L1|24h|" + (FIRST_MARK + MARK), "L1|24h|" + (FIRST_MARK + 2 * MARK))), got);
    }

    @Test
    public void warmup_marks_build_history_but_are_not_emitted() throws Exception {
        FakeHistorian.DEVICES.put(GoldenDay.device("L1"), simple("L1", -1, -1, "GOOD"));
        RecalcPlan p = plan(Collections.singletonList("L1"), READ_FROM, FIRST_MARK, FIRST_MARK + MARK, null);
        List<String> steps = new ArrayList<>();
        RecalcWalk.run(p, RecalcLoopFn.inputs(p, GoldenDay.registry(), new FakeHistorian(true), "L1"),
                (mark, kind, prior, longResult, result, emitted, assumed) -> steps.add(mark + "|" + kind + "|" + prior.size() + "|" + emitted));
        List<String> expected = new ArrayList<>();
        for (int i = 0; i < GoldenDay.PERSISTENCE + 2; i++) {
            long mark = READ_FROM + DAY + i * MARK;
            // CHG-421: the history keeps one entry per window for the persistence span ((P - 1) windows back), not 3 entries
            for (String kind : new String[]{"12h", "24h"}) {
                expected.add(mark + "|" + kind + "|" + i + "|" + (mark >= FIRST_MARK));
            }
        }
        assertEquals("three warm-up marks feed the history (0, 1, 2 prior windows), then the first mark sees all of them", expected, steps);
    }

    @Test
    public void marks_are_on_live_15_min_grid() throws Exception {
        FakeHistorian.DEVICES.put(GoldenDay.device("L1"), simple("L1", -1, -1, "GOOD"));
        long readFrom = READ_FROM + 7 * GoldenDay.MIN + 13_000L;                          // not on any grid
        RecalcPlan p = plan(Collections.singletonList("L1"), readFrom, FIRST_MARK + MARK, FIRST_MARK + 3 * MARK, null);
        assertEquals("the first mark the walk computes", READ_FROM + DAY + MARK, p.walkStartMs());
        List<ObjectNode> rows = recalc(p, new FakeHistorian(true));
        assertEquals(3 * 2, rows.size());
        for (ObjectNode n : rows) {
            long end = n.path("windowEndMs").asLong();
            assertEquals("windowEnd % 900000 == 0: " + end, 0, end % 900_000L);
            long length = "12h".equals(n.path("window_kind").asText()) ? 12 * HOUR : DAY;
            assertEquals(end - length, n.path("windowStartMs").asLong());
        }
    }

    /**
     * The brief's "bad_quality_rows_are_not_valid", named for what holds (controller ruling): a BAD row is read with its
     * stored verdict, kept (the live parser keeps a BAD tuple valid) and counted by G0 as bad - never a hole, never GOOD.
     */
    @Test
    public void bad_quality_rows_are_kept_and_counted_bad() throws Exception {
        FakeHistorian.DEVICES.put(GoldenDay.device("L1"), simple("L1", -1, -1, "BAD"));
        RecalcPlan p = plan(Collections.singletonList("L1"), READ_FROM, FIRST_MARK, FIRST_MARK, null);
        List<CplmNormalizedSample> read = RecalcLoopFn.read(new FakeHistorian(true), p, "L1");
        assertEquals(p.lastMarkMs - READ_FROM, read.size() * GoldenDay.GRID_MS);
        for (CplmNormalizedSample s : read) {
            assertFalse(s.isGoodQuality());
            assertTrue("kept, as the live parser keeps a BAD tuple", s.isValid);
        }
        ObjectNode bad = row(recalc(p, new FakeHistorian(true)), "L1", "24h", FIRST_MARK);
        assertEquals("every row counted", 8640, bad.path("sample_count").asInt());
        assertEquals("FAIL", bad.path("gate0_status").asText());
        assertEquals("BAD_QUALITY", bad.path("gate0_reason").asText());
        assertEquals(1.0, bad.path("bad_quality_pct").asDouble(), 0);
        assertEquals("INSUFFICIENT_DATA", bad.path("diagnosis").asText());

        // an older historian without the measurement: the same rows are assumed GOOD, as before
        ObjectNode assumed = row(recalc(p, new FakeHistorian(false)), "L1", "24h", FIRST_MARK);
        assertEquals("PASS", assumed.path("gate0_status").asText());
    }

    @Test
    public void reads_four_days_per_loop_without_row_limit_error() throws Exception {
        long fourDays = 4 * DAY;
        FakeHistorian.DEVICES.put(GoldenDay.device("L1"), dense("L1", 5_000L));
        FakeHistorian.DEVICES.put(GoldenDay.device("L9"), dense("L9", 1_000L));
        FakeHistorian.DEVICES.put(GoldenDay.device("L0"), dense("L0", 500L));
        RecalcPlan p = plan(Arrays.asList("L1", "L9", "L0"), READ_FROM, READ_FROM + DAY, READ_FROM + fourDays, null);
        assertEquals("4 days x 86,400 x 1.2 (a 1 s floor)", 414_720L, p.rowLimit());
        assertEquals(69_120, RecalcLoopFn.read(new FakeHistorian(true), p, "L1").size());
        assertTrue(FakeHistorian.READS.get(0).endsWith("|" + READ_FROM + "|" + (READ_FROM + fourDays) + "|414720"));
        // the denser reads are counted, not held: the row limit is what is under test
        assertEquals("a 1 s loop reads its 4 days", 345_600L, new FakeHistorian(true).count(p.deviceOf("L9"), "L9", READ_FROM, READ_FROM + fourDays, p.rowLimit()));
        try {
            new FakeHistorian(true).count(p.deviceOf("L0"), "L0", READ_FROM, READ_FROM + fourDays, p.rowLimit());
            fail("a loop faster than 1 s is past the limit: the run must fail, naming the device");
        } catch (IotDbLoopReader.TooManyRowsException e) {
            assertTrue(e.getMessage().contains(GoldenDay.device("L0")));
        }
    }

    @Test
    public void arguments_follow_the_cplm_api_contract() throws Exception {
        String targets = "[{\"loop_id\":\"FIC-101\",\"window_kind\":\"12h\",\"from_ms\":" + FIRST_MARK + ",\"to_ms\":" + (FIRST_MARK + MARK) + "}]";
        RecalcPlan p = RecalcPlan.fromArgs(ParameterTool.fromArgs(GoldenDay.args(RUN_A, Arrays.asList(GoldenDay.FIC, GoldenDay.PIC), true,
                READ_FROM, FIRST_MARK, LAST_MARK, targets)), Collections.emptyMap());
        assertEquals(RUN_A, p.analysisRunId);
        assertEquals("kafka:9092", p.brokers);
        assertEquals(Arrays.asList(GoldenDay.FIC, GoldenDay.PIC), p.loopIds());
        assertEquals("root.hdpe.cpm.FIC_101", p.loop(GoldenDay.FIC).device);
        assertEquals("FLOW", p.loop(GoldenDay.FIC).loopType);
        assertEquals(GoldenDay.SITE, p.loop(GoldenDay.FIC).site);
        assertEquals(GoldenDay.FIC_ASSET, p.loop(GoldenDay.FIC).assetUuid);
        assertTrue("asset_uuid null: none", p.loop(GoldenDay.PIC).assetUuid == null);
        assertEquals(READ_FROM, p.readFromMs);
        assertEquals(2, p.parallelism);
        assertEquals(BackfillBundles.hash(GoldenDay.FIC_BUNDLE), p.bundle.hash);
        assertEquals(new HashSet<>(Arrays.asList("12h", "24h")), p.fuseKinds);
        assertTrue(p.emits(GoldenDay.FIC, "12h", FIRST_MARK + MARK));
        assertFalse(p.emits(GoldenDay.FIC, "12h", FIRST_MARK + 2 * MARK));
        assertFalse(p.emits(GoldenDay.FIC, "24h", FIRST_MARK));
        assertFalse(p.emits(GoldenDay.PIC, "12h", FIRST_MARK));
        assertEquals("a peer outside the run is read from the same historian root",
                "root.hdpe.cpm.TIC_909", p.deviceOf(GoldenDay.MISSING_PEER));

        RecalcPlan every = RecalcPlan.fromArgs(ParameterTool.fromArgs(GoldenDay.args(RUN_B, Collections.singletonList(GoldenDay.PIC), false,
                READ_FROM, FIRST_MARK, LAST_MARK, null)), Collections.emptyMap());
        assertTrue("no --targets-b64: every mark", every.emits(GoldenDay.PIC, "24h", LAST_MARK));
        assertFalse("but never before the first mark", every.emits(GoldenDay.PIC, "24h", FIRST_MARK - MARK));
        assertTrue(every.bundle == null);

        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        CplmBackfillRecalcJob.build(env, every, GoldenDay.registry(), new FakeHistorian(true));
        assertEquals(RuntimeExecutionMode.BATCH, env.getConfiguration().get(ExecutionOptions.RUNTIME_MODE));
        assertEquals(2, env.getParallelism());
        try {
            plan(Collections.singletonList("L1"), READ_FROM, READ_FROM + DAY - MARK, LAST_MARK, null);
            fail("a first mark without a full day behind it cannot be recalculated");
        } catch (IllegalArgumentException expected) {
            assertTrue(expected.getMessage().contains("--first-mark-ms"));
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────────────────────────

    private static List<String> runJob(String[] args) throws Exception {
        RecalcPlan p = RecalcPlan.fromArgs(ParameterTool.fromArgs(args), Collections.emptyMap());
        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        List<String> out = new ArrayList<>();
        try (CloseableIterator<String> it = CplmBackfillRecalcJob.build(env, p, GoldenDay.registry(), new FakeHistorian(true)).executeAndCollect()) {
            while (it.hasNext()) out.add(it.next());
        }
        return out;
    }

    /** loop|kind|end -> row; the live side keeps the marks from the first mark on (the warm-up is behind them). */
    private static Map<String, ObjectNode> byWindow(List<String> json, boolean live) throws Exception {
        Map<String, ObjectNode> out = new TreeMap<>();
        for (String j : json) {
            ObjectNode n = (ObjectNode) M.readTree(j);
            long end = n.path("windowEndMs").asLong();
            if (live && (end < FIRST_MARK || end > LAST_MARK)) continue;
            String key = n.path("loop_id").asText() + "|" + n.path("window_kind").asText() + "|" + end;
            if (out.put(key, n) != null) fail("two rows for " + key);
        }
        return out;
    }

    private static ObjectNode strip(ObjectNode n) {
        ObjectNode c = n.deepCopy();
        removeLineage(c);
        return c;
    }

    private static void removeLineage(JsonNode n) {
        if (n.isObject()) {
            ((ObjectNode) n).remove(LINEAGE);
            for (JsonNode child : n) removeLineage(child);
        } else if (n.isArray()) {
            for (JsonNode child : n) removeLineage(child);
        }
    }

    private static String diff(ObjectNode a, ObjectNode b) {
        StringBuilder sb = new StringBuilder();
        Set<String> names = new HashSet<>();
        a.fieldNames().forEachRemaining(names::add);
        b.fieldNames().forEachRemaining(names::add);
        for (String f : new java.util.TreeSet<>(names)) {
            if (!a.path(f).equals(b.path(f))) sb.append(f).append(": live=").append(a.path(f)).append(" recalc=").append(b.path(f)).append("; ");
        }
        return sb.toString();
    }

    /** {@code extra}: further arguments (CHG-232 3.2b: the live jobs' plant clock), appended as given. */
    static RecalcPlan plan(List<String> loops, long readFrom, long firstMark, long lastMark, String targets, String... extra) {
        StringBuilder sb = new StringBuilder("--analysis-run-id ").append(RUN_A).append(" --loops-b64 ").append(GoldenDay.loopsB64(loops))
                .append(" --read-from-ms ").append(readFrom).append(" --first-mark-ms ").append(firstMark).append(" --last-mark-ms ").append(lastMark);
        if (targets != null) sb.append(" --targets-b64 ").append(GoldenDay.b64(targets));
        for (String e : extra) sb.append(' ').append(e);
        return RecalcPlan.fromArgs(ParameterTool.fromArgs(sb.toString().split(" ")), Collections.emptyMap());
    }

    static List<ObjectNode> recalc(RecalcPlan p, FakeHistorian historian) throws Exception {
        RecalcLoopFn fn = new RecalcLoopFn(p, GoldenDay.registry(), historian);
        fn.open(new org.apache.flink.configuration.Configuration());
        List<String> out = new ArrayList<>();
        for (String loop : p.loopIds()) fn.recalculate(loop, out::add, record -> { });
        List<ObjectNode> rows = new ArrayList<>();
        for (String j : out) rows.add((ObjectNode) M.readTree(j));
        return rows;
    }

    static ObjectNode row(List<ObjectNode> rows, String loop, String kind, long end) {
        for (ObjectNode n : rows) {
            if (loop.equals(n.path("loop_id").asText()) && kind.equals(n.path("window_kind").asText()) && n.path("windowEndMs").asLong() == end) return n;
        }
        throw new AssertionError("no row " + loop + "|" + kind + "|" + end + " among " + rows.size());
    }

    /** A plain loop on the jittered 10 s grid: a slow sine, a hole [holeFromH, holeToH) after the read start, one quality. */
    private static FakeHistorian.Series simple(String loop, double holeFromH, double holeToH, String quality) {
        return (fromMs, toMs) -> {
            List<FakeHistorian.Point> out = new ArrayList<>();
            for (long k = Math.max(0, (fromMs - READ_FROM) / GoldenDay.GRID_MS - 1); GoldenDay.ts(k) < toMs; k++) {
                long ts = GoldenDay.ts(k);
                long t = ts - READ_FROM;
                if (ts < fromMs || (t >= holeFromH * HOUR && t < holeToH * HOUR)) continue;
                double pv = 50 + Math.sin(2 * Math.PI * t / (3.0 * HOUR)) + 0.1 * GoldenDay.noise(k, loop.hashCode());
                out.add(new FakeHistorian.Point(ts, pv, 50, 40 + 0.5 * GoldenDay.noise(k, 7), null, "AUT", quality));
            }
            return out;
        };
    }

    /** A loop sampled every {@code gridMs}, exactly on the grid. */
    private static FakeHistorian.Series dense(String loop, long gridMs) {
        return (fromMs, toMs) -> {
            List<FakeHistorian.Point> out = new ArrayList<>();
            for (long ts = fromMs - Math.floorMod(fromMs - READ_FROM, gridMs); ts < toMs; ts += gridMs) {
                if (ts >= fromMs) out.add(new FakeHistorian.Point(ts, 50, 50, 40, null, "AUT", "GOOD"));
            }
            return out;
        };
    }
}
