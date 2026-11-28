package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.engine.SignalMath;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static org.junit.Assert.assertEquals;

/**
 * CHG-232 fix round 1 (review Important 1): the grid the live tuples declare, estimated from the stored timestamps,
 * must not drift with scattered missing samples - otherwise G0's expected count falls and a sparse window reads as
 * complete. Ruling: a median, rounded to whole seconds, at least 1 s. It is the median over two-interval spans (half
 * of t[i+2] - t[i]): on a clean grid and with scattered drops that is the median interval, and it also survives the
 * plant's whole-second stamps around its grid (4 s / 6 s on 5 s), where a single-interval median says 4 or 6.
 */
public class RecalcGridTest {
    private static final long GRID = 5_000L;

    @Before
    public void reset() {
        FakeHistorian.reset();
    }

    /** One sample per 5 s from the read start; {@code jitter} = the plant's whole-second stamps (+1 s on odd k); a fraction dropped at random. */
    private static List<FakeHistorian.Point> points(long fromMs, long toMs, boolean jitter, double dropRate) {
        List<FakeHistorian.Point> out = new ArrayList<>();
        for (long k = Math.max(0, (fromMs - READ_FROM) / GRID - 1); ; k++) {
            long ts = READ_FROM + k * GRID + (jitter && k % 2 == 1 ? 1_000L : 0L);
            if (ts >= toMs) break;
            if (ts < fromMs || GoldenDay.noise(k, 11) < -1 + 2 * dropRate) continue;
            double t = ts - READ_FROM;
            out.add(new FakeHistorian.Point(ts, 50 + Math.sin(t / 3_600_000.0) + 0.1 * GoldenDay.noise(k, 12), 50,
                    40 + 0.5 * GoldenDay.noise(k, 13), null, "AUT", "GOOD"));
        }
        return out;
    }

    private static List<CplmNormalizedSample> samples(List<FakeHistorian.Point> points) {
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (FakeHistorian.Point p : points) {
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.eventTsMs = p.ts;
            out.add(s);
        }
        return out;
    }

    private static int estimate(boolean jitter, double dropRate) {
        return RecalcWalk.estimateGridSeconds(samples(points(READ_FROM, READ_FROM + 24 * GoldenDay.HOUR, jitter, dropRate)));
    }

    @Test
    public void the_grid_is_a_median_unmoved_by_scattered_drops() {
        assertEquals("clean 5 s grid", 5, estimate(false, 0));
        assertEquals("about 8 % scattered drops", 5, estimate(false, 0.08));
        assertEquals("about 20 % scattered drops", 5, estimate(false, 0.20));
        assertEquals("the plant's 4 s / 6 s stamps", 5, estimate(true, 0));
        assertEquals("the plant's stamps, about 8 % dropped", 5, estimate(true, 0.08));
        assertEquals("the plant's stamps, about 20 % dropped", 5, estimate(true, 0.20));
        // why not the single-interval median: on the plant's stamps it is 4 s or 6 s, never 5 s
        double single = SignalMath.inferSamplePeriodSec(samples(points(READ_FROM, READ_FROM + 24 * GoldenDay.HOUR, true, 0)));
        assertEquals(6.0, single, 0);
        // the golden day's 9 s / 11 s stamps on its 10 s grid
        List<CplmNormalizedSample> golden = new ArrayList<>();
        for (long k = 0; k < 1000; k++) {
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.eventTsMs = GoldenDay.ts(k);
            golden.add(s);
        }
        assertEquals(10, RecalcWalk.estimateGridSeconds(golden));
    }

    @Test
    public void the_grid_is_at_least_one_second_and_needs_three_samples() {
        List<CplmNormalizedSample> fast = new ArrayList<>();
        for (int i = 0; i < 100; i++) {
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.eventTsMs = READ_FROM + i * 200L;
            fast.add(s);
        }
        assertEquals("sub-second data: 1 s", 1, RecalcWalk.estimateGridSeconds(fast));
        assertEquals("two samples: no estimate", 0, RecalcWalk.estimateGridSeconds(fast.subList(0, 2)));
    }

    /**
     * G0 as live would compute it: the live tuples declare 5 s, so the expected count of a 24 h window is 17,280 and the
     * completeness is the real count over it - 8 % or 20 % missing stays under 0.95 and the window stays INSUFFICIENT_DATA.
     */
    @Test
    public void g0_with_scattered_drops_behaves_as_live() throws Exception {
        for (double rate : new double[]{0.08, 0.20}) {
            FakeHistorian.reset();
            FakeHistorian.DEVICES.put(GoldenDay.device("L1"), (from, to) -> points(from, to, true, rate));
            List<ObjectNode> rows = CplmBackfillRecalcJobTest.recalc(
                    CplmBackfillRecalcJobTest.plan(Collections.singletonList("L1"), READ_FROM, FIRST_MARK, FIRST_MARK, null), new FakeHistorian(true));
            ObjectNode w24 = CplmBackfillRecalcJobTest.row(rows, "L1", "24h", FIRST_MARK);
            String at = "drop rate " + rate;
            assertEquals(at, 17_280, w24.path("expected_sample_count").asInt());
            int n = w24.path("sample_count").asInt();
            assertEquals(at + ": the real count over the declared grid", n / 17_280.0, w24.path("completeness").asDouble(), 1e-9);
            assertEquals(at, (1 - rate) * 17_280, n, 17_280 * 0.02);
            assertEquals(at, "FAIL", w24.path("gate0_status").asText());
            assertEquals(at, "INSUFFICIENT_DATA", w24.path("diagnosis").asText());
        }
    }
}
