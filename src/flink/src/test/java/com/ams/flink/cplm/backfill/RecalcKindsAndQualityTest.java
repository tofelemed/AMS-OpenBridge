package com.ams.flink.cplm.backfill;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;

import static com.ams.flink.cplm.backfill.CplmBackfillRecalcJobTest.plan;
import static com.ams.flink.cplm.backfill.CplmBackfillRecalcJobTest.recalc;
import static com.ams.flink.cplm.backfill.CplmBackfillRecalcJobTest.row;
import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.HOUR;
import static com.ams.flink.cplm.backfill.GoldenDay.MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * Data-gap backfill, final review C:
 * <ul>
 *   <li>C-I2 (ruling (c)): the run fuses and emits the kinds of {@code --fuse-window-kinds} (cplm-api passes its
 *       Cplm:Backfill:WindowKinds) - and "no targets" means every mark of THOSE kinds, not of a default;</li>
 *   <li>C-I3 (ruling (b)): a recalculated row whose window holds a historian row without a stored quality (written before
 *       the quality measurement existed, read as GOOD by assumption) carries {@code "historian_quality_assumed": true} -
 *       detected as the replay job detects its HISTORIAN_QUALITY_ASSUMED flag; the key is absent otherwise.</li>
 * </ul>
 */
public class RecalcKindsAndQualityTest {
    private static final String KEY = CplmBackfillRecalcJob.QUALITY_ASSUMED_KEY;
    /** The quality cut-over in the C-I3 scenario: rows before 12:00 on day 1 were written before the measurement existed. */
    private static final long CUT_OVER = READ_FROM + 12 * HOUR;

    @Before
    public void reset() {
        FakeHistorian.reset();
    }

    /** A plain loop on the golden day's grid; rows before {@code noQualityBefore} carry no stored quality. */
    private static FakeHistorian.Series series(long noQualityBefore) {
        return (fromMs, toMs) -> {
            List<FakeHistorian.Point> out = new ArrayList<>();
            for (long k = Math.max(0, (fromMs - READ_FROM) / GoldenDay.GRID_MS - 1); GoldenDay.ts(k) < toMs; k++) {
                long ts = GoldenDay.ts(k);
                if (ts < fromMs) continue;
                double pv = 50 + Math.sin(2 * Math.PI * (ts - READ_FROM) / (3.0 * HOUR)) + 0.1 * GoldenDay.noise(k, 11);
                out.add(new FakeHistorian.Point(ts, pv, 50, 40 + 0.5 * GoldenDay.noise(k, 7), null, "AUT", ts < noQualityBefore ? null : "GOOD"));
            }
            return out;
        };
    }

    private static Set<String> windows(List<ObjectNode> rows) {
        Set<String> out = new LinkedHashSet<>();
        for (ObjectNode n : rows) out.add(n.path("window_kind").asText() + "|" + n.path("windowEndMs").asLong());
        return out;
    }

    // ── C-I2 ──────────────────────────────────────────────────────────────────────────────────────────────────────────

    @Test
    public void fuse_window_kinds_decide_what_is_calculated_and_emitted() throws Exception {
        FakeHistorian.DEVICES.put(GoldenDay.device("L1"), series(Long.MIN_VALUE));
        long last = FIRST_MARK + MARK;
        assertEquals("default: the Fusion job's own 12h,24h", new HashSet<>(Arrays.asList("12h", "24h")),
                plan(Collections.singletonList("L1"), READ_FROM, FIRST_MARK, last, null).fuseKinds);

        // the plant opts Fusion into 4h: no targets = every mark of all three kinds
        RecalcPlan three = plan(Collections.singletonList("L1"), READ_FROM, FIRST_MARK, last, null, "--fuse-window-kinds", "4h,12h,24h");
        assertTrue(three.emits("L1", "4h", FIRST_MARK));
        assertEquals(new LinkedHashSet<>(Arrays.asList("4h|" + FIRST_MARK, "12h|" + FIRST_MARK, "24h|" + FIRST_MARK,
                "4h|" + last, "12h|" + last, "24h|" + last)), windows(recalc(three, new FakeHistorian(true))));

        // narrowed to 24h: no 12h row nobody planned, and the walk fuses 24h only (no 12h history either)
        RecalcPlan day = plan(Collections.singletonList("L1"), READ_FROM, FIRST_MARK, last, null, "--fuse-window-kinds", "24h");
        assertFalse("not a fused kind: never emitted", day.emits("L1", "12h", FIRST_MARK));
        assertEquals(new LinkedHashSet<>(Arrays.asList("24h|" + FIRST_MARK, "24h|" + last)), windows(recalc(day, new FakeHistorian(true))));
        Set<String> walked = new HashSet<>();
        RecalcWalk.run(day, RecalcLoopFn.inputs(day, GoldenDay.registry(), new FakeHistorian(true), "L1"),
                (mark, kind, prior, longResult, result, emitted, assumed) -> walked.add(kind));
        assertEquals(Collections.singleton("24h"), walked);

        // a target of a kind outside the set is ignored and logged, as before
        String targets = "[{\"loop_id\":\"L1\",\"window_kind\":\"12h\",\"from_ms\":" + FIRST_MARK + ",\"to_ms\":" + last + "}]";
        assertEquals(Collections.singleton("12h"),
                plan(Collections.singletonList("L1"), READ_FROM, FIRST_MARK, last, targets, "--fuse-window-kinds", "24h").ignoredTargetKinds());
    }

    @Test
    public void fuse_window_kinds_the_long_job_never_computes_fail_the_run() {
        for (String bad : new String[]{"6h", "12h,1d", ","}) {
            try {
                plan(Collections.singletonList("L1"), READ_FROM, FIRST_MARK, FIRST_MARK, null, "--fuse-window-kinds", bad);
                fail("--fuse-window-kinds " + bad + " recalculates nothing: it must fail the run");
            } catch (IllegalArgumentException expected) {
                assertTrue(expected.getMessage(), expected.getMessage().contains("--fuse-window-kinds"));
            }
        }
        assertEquals(new LinkedHashSet<>(Arrays.asList("12h", "24h")), RecalcPlan.fuseKinds(" 12h , 24h ,"));
    }

    // ── C-I3 ──────────────────────────────────────────────────────────────────────────────────────────────────────────

    @Test
    public void a_window_over_rows_without_stored_quality_is_flagged() throws Exception {
        String loop = GoldenDay.LIC;                                           // no peers in the registry
        FakeHistorian.DEVICES.put(GoldenDay.device(loop), series(CUT_OVER));
        RecalcPlan p = plan(Collections.singletonList(loop), READ_FROM, FIRST_MARK, FIRST_MARK, null);
        List<ObjectNode> rows = recalc(p, new FakeHistorian(true));

        ObjectNode day = row(rows, loop, "24h", FIRST_MARK);                   // [00:45, 24:45): holds 00:45-12:00
        ObjectNode half = row(rows, loop, "12h", FIRST_MARK);                  // [12:45, 24:45): every row stored
        assertTrue("the 24 h window holds rows from before the cut-over", day.path(KEY).asBoolean(false));
        assertFalse("the 12 h window holds stored quality only: no key", half.has(KEY));
        assertEquals("the verdict itself is unchanged (GOOD assumed, as the replay job)", "PASS", day.path("gate0_status").asText());

        // a device without the measurement: every window is flagged
        for (ObjectNode n : recalc(p, new FakeHistorian(false))) assertTrue(n.toString(), n.path(KEY).asBoolean(false));
        // after the cut-over only: nothing flagged
        FakeHistorian.DEVICES.put(GoldenDay.device(loop), series(Long.MIN_VALUE));
        for (ObjectNode n : recalc(p, new FakeHistorian(true))) assertFalse(n.toString(), n.has(KEY));
    }

    @Test
    public void a_peer_row_without_stored_quality_flags_the_window_too() throws Exception {
        // FIC-101's own rows all carry quality; its peer PIC-202 (G13 reads its quality) has none stored
        FakeHistorian.DEVICES.put(GoldenDay.device(GoldenDay.FIC), series(Long.MIN_VALUE));
        FakeHistorian.DEVICES.put(GoldenDay.device(GoldenDay.PIC), series(Long.MAX_VALUE));
        RecalcPlan p = plan(Collections.singletonList(GoldenDay.FIC), READ_FROM, FIRST_MARK, FIRST_MARK, null);
        for (ObjectNode n : recalc(p, new FakeHistorian(true))) assertTrue(n.toString(), n.path(KEY).asBoolean(false));

        FakeHistorian.DEVICES.put(GoldenDay.device(GoldenDay.PIC), series(Long.MIN_VALUE));
        for (ObjectNode n : recalc(p, new FakeHistorian(true))) assertFalse(n.toString(), n.has(KEY));
    }
}
