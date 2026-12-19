package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.LivePathRig;
import com.ams.flink.cplm.config.BackfillBundles;
import com.ams.flink.cplm.evidence.EmissionStamp;
import com.ams.flink.cplm.evidence.EvidencePolicy;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.datastream.SingleOutputStreamOperator;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.util.CloseableIterator;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;
import java.util.TreeSet;

import static com.ams.flink.cplm.backfill.GoldenDay.DAY;
import static com.ams.flink.cplm.backfill.GoldenDay.FIC;
import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.HOUR;
import static com.ams.flink.cplm.backfill.GoldenDay.LIC;
import static com.ams.flink.cplm.backfill.GoldenDay.M;
import static com.ams.flink.cplm.backfill.GoldenDay.MIN;
import static com.ams.flink.cplm.backfill.GoldenDay.PIC;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * CHG-232 (Task 3.2b): the recalculation's boundary evidence sets. At a target mark that is a plant boundary for its
 * window kind - the live jobs' own decision ({@code EvidencePolicy.boundary}: the plant day start, and twelve hours later
 * for 12h, CHG-102 5a / CHG-106), from the same plant clock arguments - the job emits the set the live Long and Fusion
 * jobs emit there: the same records, plus provenance purpose BACKFILL and the run's analysis_run_id. At any other mark,
 * a warm-up mark included, it emits none; without the live plant clock it emits none at all.
 */
public class RecalcEvidenceTest {
    private static final String RUN_A = CplmBackfillRecalcJobTest.RUN_A, RUN_B = "22222222-2222-2222-2222-222222222222";
    /** Marun's plant clock as the live Long and Fusion jobs get it: IR (+03:30), plant day 06:00 = 02:30Z. */
    private static final String[] MARUN = {"--plant-time-zone", "IR", "--plant-day-start", "06:00", "--evidence-boundary-kinds", "12h,24h"};
    private static final long DAY2 = READ_FROM + DAY;                                  // 2026-11-21 00:00Z
    private static final long MARUN_06 = DAY2 + 2 * HOUR + 30 * MIN;

    @Before
    public void reset() {
        FakeHistorian.reset();
        GoldenDay.registerHistorian();
    }

    @Test
    public void evidence_emitted_only_for_target_boundary_marks() throws Exception {
        // UTC, plant day 13:00: 01:00Z is a 12 h boundary (13:00 + 12 h) and never a 24 h one. FIC-101 targets both kinds
        // over 00:45-01:30; LIC-303 targets 12h from 01:15 only, so its 01:00 boundary is not a target.
        long b12 = DAY2 + HOUR;
        String targets = "[" + range(FIC, "12h", DAY2 + 45 * MIN, DAY2 + 90 * MIN) + "," + range(FIC, "24h", DAY2 + 45 * MIN, DAY2 + 90 * MIN)
                + "," + range(LIC, "12h", DAY2 + 75 * MIN, DAY2 + 90 * MIN) + "]";
        Out a = run(CplmBackfillRecalcJobTest.plan(Arrays.asList(FIC, LIC), READ_FROM, DAY2 + 45 * MIN, DAY2 + 90 * MIN, targets,
                "--plant-time-zone", "UTC", "--plant-day-start", "13:00"));
        assertEquals("FIC-101 12h + 24h at 4 marks, LIC-303 12h at 2", 10, a.rows.size());
        assertEquals("one set: the targeted 12 h boundary", Collections.singleton(FIC + "|12h|" + b12), sets(a.evidence).keySet());
        assertBoundarySets(sets(a.evidence));

        // Marun's clock: 02:30Z is a boundary for both kinds; no --targets-b64, so every mark from the first is a target
        Out b = run(CplmBackfillRecalcJobTest.plan(Collections.singletonList(LIC), READ_FROM, DAY2 + 2 * HOUR + 15 * MIN,
                DAY2 + 2 * HOUR + 45 * MIN, null, MARUN));
        assertEquals("3 marks x 2 kinds", 6, b.rows.size());
        assertEquals(new TreeSet<>(Arrays.asList(LIC + "|12h|" + MARUN_06, LIC + "|24h|" + MARUN_06)), sets(b.evidence).keySet());
        assertBoundarySets(sets(b.evidence));
    }

    @Test
    public void evidence_set_equals_live_set_for_the_same_window() throws Exception {
        // the live jobs at Marun's clock; the interval only throttles FINDING evidence (it never holds a boundary set), raised
        // here so the live side keeps a few findings in memory instead of one an hour
        List<String> live;
        EvidencePolicy livePolicy = EvidencePolicy.fromArgs(plus(MARUN, "--evidence-min-interval-min", "100000"));
        try (LivePathRig rig = new LivePathRig(GoldenDay.SITE, BackfillBundles.KEY, GoldenDay.liveControl(), livePolicy)) {
            for (long k = 0; GoldenDay.ts(k) < MARUN_06; k++) {
                for (String loop : GoldenDay.LOOPS) {
                    FakeHistorian.Point p = GoldenDay.point(loop, k);
                    if (p != null) rig.tuple(GoldenDay.tuple(loop, p));
                }
            }
            rig.clock(MARUN_06);
            live = rig.evidence();
        }
        // cplm-api's two segments (FIC-101 under its bundle, the others under none) through the real BATCH job graph
        List<String> bounded = new ArrayList<>(), rows = new ArrayList<>();
        rows.addAll(runJob(plus(GoldenDay.args(RUN_A, Collections.singletonList(FIC), true, GoldenDay.RECALC_READ_FROM, FIRST_MARK, MARUN_06, null), MARUN), bounded));
        rows.addAll(runJob(plus(GoldenDay.args(RUN_B, Arrays.asList(PIC, LIC), false, GoldenDay.RECALC_READ_FROM, FIRST_MARK, MARUN_06, null), MARUN), bounded));
        assertEquals("3 loops x 2 kinds x 8 marks", 48, rows.size());

        Map<String, List<ObjectNode>> liveSets = new TreeMap<>();
        for (Map.Entry<String, List<ObjectNode>> e : sets(live).entrySet()) {
            // the 12h / 24h windows ending at 06:00 local (a 4h window there may carry a FINDING of its own)
            if (e.getKey().endsWith("|" + MARUN_06) && !e.getKey().contains("|4h|")) liveSets.put(e.getKey(), e.getValue());
        }
        Map<String, List<ObjectNode>> boundedSets = sets(bounded);
        assertEquals("the live sets at Marun's 06:00: 3 loops x 2 kinds", 6, liveSets.size());
        assertEquals("the same sets, none missing, none extra", liveSets.keySet(), boundedSets.keySet());
        for (String key : liveSets.keySet()) {
            Map<String, ObjectNode> l = byRecord(key, liveSets.get(key), null);
            Map<String, ObjectNode> b = byRecord(key, boundedSets.get(key), key.startsWith(FIC) ? RUN_A : RUN_B);
            assertEquals(key + ": the same artifacts and chunks", l.keySet(), b.keySet());
            for (String r : l.keySet()) {
                if (!l.get(r).equals(b.get(r))) fail(key + " " + r + " differs:\n live=" + l.get(r) + "\n recalc=" + b.get(r));
            }
            assertTrue(key + ": the G15 decision record", l.values().stream().anyMatch(n -> "decision_record".equals(n.path("artifact_kind").asText())));
        }
        assertTrue("the Long tier's artifacts are in the sets", boundedSets.values().stream().flatMap(List::stream)
                .anyMatch(n -> "G5".equals(n.path("gate_id").asText()) && "EVIDENCE_MANIFEST".equals(n.path("record_kind").asText())));
        assertTrue("chunked artifacts", bounded.stream().anyMatch(j -> j.contains("\"record_kind\":\"EVIDENCE_CHUNK\"")));
    }

    @Test
    public void evidence_carries_purpose_backfill_and_run_id() throws Exception {
        Out out = run(CplmBackfillRecalcJobTest.plan(Collections.singletonList(LIC), READ_FROM, DAY2 + 2 * HOUR + 15 * MIN,
                DAY2 + 2 * HOUR + 45 * MIN, null, MARUN));
        Map<String, List<ObjectNode>> sets = sets(out.evidence);
        assertEquals(2, sets.size());
        for (Map.Entry<String, List<ObjectNode>> set : sets.entrySet()) {
            String kind = set.getKey().split("\\|")[1];
            ObjectNode row = CplmBackfillRecalcJobTest.row(rows(out), LIC, kind, MARUN_06);
            assertEquals("the official row the archiver checks carries this run", RUN_A, row.path("analysis_run_id").asText());
            int decisions = 0;
            for (ObjectNode n : set.getValue()) {
                assertEquals(36, n.path("method_run_id").asText().length());           // the live evidence sink's record key
                if (!"EVIDENCE_MANIFEST".equals(n.path("record_kind").asText())) continue;
                JsonNode p = n.path("provenance");
                assertEquals("BACKFILL", p.path("purpose").asText());
                assertEquals(RUN_A, p.path("analysis_run_id").asText());
                assertEquals("BOUNDARY", p.path("emission_reason").asText());
                assertEquals(kind, p.path("boundary_kind").asText());
                assertEquals("+03:30", p.path("plant_tz").asText());
                assertEquals("2026-11-21T06:00:00+03:30", p.path("boundary_local_end").asText());
                assertEquals(EmissionStamp.boundarySetId(LIC, kind, MARUN_06), p.path("boundary_set_id").asText());
                assertEquals(String.valueOf(MARUN_06), p.path("window_end_ms").asText());
                assertEquals(MARUN_06, n.path("emitted_at_ms").asLong());
                if ("G15".equals(n.path("gate_id").asText()) && "decision_record".equals(n.path("artifact_kind").asText())) {
                    decisions++;
                    assertEquals("the G15 record tells the archiver complete from incomplete", row.path("diagnosis").asText(),
                            p.path("case_state").asText());
                }
            }
            assertEquals(set.getKey() + ": one G15 decision record", 1, decisions);
        }
    }

    @Test
    public void no_evidence_for_warmup_marks() throws Exception {
        // UTC, plant day 00:15: 00:15Z is a boundary for both kinds - a warm-up mark when the first mark is 00:30
        String[] clock = {"--plant-time-zone", "UTC", "--plant-day-start", "00:15"};
        long warm = DAY2 + 15 * MIN;
        RecalcPlan p = CplmBackfillRecalcJobTest.plan(Collections.singletonList(LIC), READ_FROM, DAY2 + 30 * MIN, DAY2 + 45 * MIN, null, clock);
        List<String> walked = new ArrayList<>();
        RecalcWalk.run(p, RecalcLoopFn.inputs(p, GoldenDay.registry(), new FakeHistorian(true), LIC), (mark, kind, prior, longResult, result, emitted, assumed) -> {
            if (mark == warm) walked.add(kind + "|" + emitted + "|" + p.evidencePolicy.boundary(kind, mark) + "|" + RecalcEvidence.due(p, LIC, kind, mark));
        });
        assertEquals("the walk fused the warm-up mark, a boundary, not emitted, no set due",
                Arrays.asList("12h|false|true|false", "24h|false|true|false"), walked);
        Out out = run(p);
        assertEquals("the 2 marks after the warm-up", 4, out.rows.size());
        assertTrue("no set for the warm-up boundary", out.evidence.isEmpty());

        // the same boundary as the first mark takes its sets
        Out control = run(CplmBackfillRecalcJobTest.plan(Collections.singletonList(LIC), READ_FROM, warm, DAY2 + 45 * MIN, null, clock));
        assertEquals(new TreeSet<>(Arrays.asList(LIC + "|12h|" + warm, LIC + "|24h|" + warm)), sets(control.evidence).keySet());
    }

    /** cplm-api's arguments as they are today carry no plant clock: no evidence (a UTC guess would invent boundaries). */
    @Test
    public void no_evidence_without_the_live_plant_clock() throws Exception {
        RecalcPlan p = CplmBackfillRecalcJobTest.plan(Collections.singletonList(LIC), READ_FROM, DAY2 + 2 * HOUR + 15 * MIN, DAY2 + 2 * HOUR + 45 * MIN, null);
        assertTrue(p.evidenceOffReason, p.evidenceOffReason.contains("--plant-time-zone"));
        assertFalse(RecalcEvidence.due(p, LIC, "24h", MARUN_06));
        Out out = run(p);
        assertEquals("the verdicts still leave", 6, out.rows.size());
        assertTrue(out.evidence.isEmpty());

        assertTrue(RecalcEvidence.due(planAt(MARUN), LIC, "24h", MARUN_06));
        assertTrue(planAt(MARUN).evidenceOffReason == null);
        assertFalse("--evidence-emit none, as a live job started with it", RecalcEvidence.due(planAt(plus(MARUN, "--evidence-emit", "none")), LIC, "24h", MARUN_06));
        assertFalse("boundary kinds off", RecalcEvidence.due(planAt("--plant-time-zone", "IR", "--plant-day-start", "06:00",
                "--evidence-boundary-kinds", "none"), LIC, "24h", MARUN_06));
        try {
            planAt("--plant-time-zone", "Mars/Olympus");
            fail("an unknown plant zone fails the run, as it fails a live submit");
        } catch (IllegalArgumentException e) {
            assertTrue(e.getMessage(), e.getMessage().contains("Mars/Olympus"));
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────────────────────────

    /** One run's output through RecalcLoopFn, the job's own operator code: gate rows and evidence records. */
    private static final class Out {
        final List<String> rows = new ArrayList<>();
        final List<String> evidence = new ArrayList<>();
    }

    private static Out run(RecalcPlan p) throws Exception {
        RecalcLoopFn fn = new RecalcLoopFn(p, GoldenDay.registry(), new FakeHistorian(true));
        fn.open(new Configuration());
        Out out = new Out();
        for (String loop : p.loopIds()) fn.recalculate(loop, out.rows::add, out.evidence::add);
        return out;
    }

    private static List<ObjectNode> rows(Out out) throws Exception {
        List<ObjectNode> rows = new ArrayList<>();
        for (String j : out.rows) rows.add((ObjectNode) M.readTree(j));
        return rows;
    }

    private static RecalcPlan planAt(String... clock) {
        return CplmBackfillRecalcJobTest.plan(Collections.singletonList(LIC), READ_FROM, DAY2 + 2 * HOUR + 15 * MIN, DAY2 + 2 * HOUR + 45 * MIN, null, clock);
    }

    /** The real BATCH job graph (build + its evidence side output); the gate rows returned, the evidence into {@code evidence}. */
    private static List<String> runJob(String[] args, List<String> evidence) throws Exception {
        RecalcPlan p = RecalcPlan.fromArgs(ParameterTool.fromArgs(args), Collections.emptyMap());
        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        SingleOutputStreamOperator<String> recalculated = CplmBackfillRecalcJob.build(env, p, GoldenDay.registry(), new FakeHistorian(true));
        DataStream<String> both = recalculated.map(j -> "R" + j).returns(Types.STRING)
                .union(CplmBackfillRecalcJob.evidence(recalculated).map(j -> "E" + j).returns(Types.STRING));
        List<String> rows = new ArrayList<>();
        try (CloseableIterator<String> it = both.executeAndCollect()) {
            while (it.hasNext()) {
                String s = it.next();
                (s.charAt(0) == 'E' ? evidence : rows).add(s.substring(1));
            }
        }
        return rows;
    }

    /** loop|kind|window end -> the set's records (each manifest, then its chunks), from the manifests' provenance. */
    static Map<String, List<ObjectNode>> sets(List<String> records) throws Exception {
        Map<String, String> setOf = new HashMap<>();
        Map<String, List<ObjectNode>> out = new TreeMap<>();
        for (String j : records) {
            ObjectNode n = (ObjectNode) M.readTree(j);
            String key;
            if ("EVIDENCE_MANIFEST".equals(n.path("record_kind").asText())) {
                JsonNode p = n.path("provenance");
                key = p.path("loop_id").asText() + "|" + p.path("window_kind").asText() + "|" + p.path("window_end_ms").asText();
                setOf.put(n.path("evidence_id").asText(), key);
            } else {
                key = setOf.get(n.path("evidence_id").asText());
                assertNotNull("a chunk comes after its manifest: " + n.path("evidence_id").asText(), key);
            }
            out.computeIfAbsent(key, k -> new ArrayList<>()).add(n);
        }
        return out;
    }

    /** Every manifest of every set is a BOUNDARY record of its own boundary (the live stamp: kind, set id, end). */
    private static void assertBoundarySets(Map<String, List<ObjectNode>> sets) {
        for (Map.Entry<String, List<ObjectNode>> e : sets.entrySet()) {
            String[] k = e.getKey().split("\\|");
            for (ObjectNode n : e.getValue()) {
                if (!"EVIDENCE_MANIFEST".equals(n.path("record_kind").asText())) continue;
                JsonNode p = n.path("provenance");
                assertEquals(e.getKey(), "BOUNDARY", p.path("emission_reason").asText());
                assertEquals(e.getKey(), k[1], p.path("boundary_kind").asText());
                assertEquals(e.getKey(), EmissionStamp.boundarySetId(k[0], k[1], Long.parseLong(k[2])), p.path("boundary_set_id").asText());
            }
        }
    }

    /**
     * evidence id|record kind|chunk no -> the record. A recalculated manifest must carry purpose BACKFILL and its run
     * (asserted, then removed for the comparison); the G13 record's relationship_revision is the fan-out's counter, which
     * legitimately differs (as on the gate rows) and is removed on both sides.
     */
    private static Map<String, ObjectNode> byRecord(String set, List<ObjectNode> records, String run) {
        Map<String, ObjectNode> out = new LinkedHashMap<>();
        for (ObjectNode n : records) {
            ObjectNode c = n.deepCopy();
            if ("EVIDENCE_MANIFEST".equals(c.path("record_kind").asText())) {
                ObjectNode p = (ObjectNode) c.path("provenance");
                assertEquals(set, "BOUNDARY", p.path("emission_reason").asText());
                if (run != null) {
                    assertEquals(set, "BACKFILL", p.path("purpose").asText());
                    assertEquals(set, run, p.path("analysis_run_id").asText());
                    p.remove(Arrays.asList("purpose", "analysis_run_id"));
                } else {
                    assertTrue(set + ": a live manifest has no purpose", p.path("purpose").isMissingNode());
                }
                p.remove("relationship_revision");
            }
            String key = c.path("evidence_id").asText() + "|" + c.path("record_kind").asText() + "|" + c.path("chunk_no").asText("-");
            if (out.put(key, c) != null) fail(set + ": the record " + key + " twice");
        }
        return out;
    }

    private static String range(String loop, String kind, long from, long to) {
        return "{\"loop_id\":\"" + loop + "\",\"window_kind\":\"" + kind + "\",\"from_ms\":" + from + ",\"to_ms\":" + to + "}";
    }

    private static String[] plus(String[] args, String... extra) {
        String[] out = Arrays.copyOf(args, args.length + extra.length);
        System.arraycopy(extra, 0, out, args.length, extra.length);
        return out;
    }
}
