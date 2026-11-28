package com.ams.flink.cplm;

import com.ams.flink.cplm.evidence.EvidencePolicy;
import org.apache.flink.api.common.state.ListState;
import org.apache.flink.api.common.state.ListStateDescriptor;
import org.apache.flink.api.common.state.ValueState;
import org.apache.flink.api.common.state.ValueStateDescriptor;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.core.execution.JobClient;
import org.apache.flink.runtime.state.KeyedStateBackend;
import org.apache.flink.runtime.state.VoidNamespace;
import org.apache.flink.runtime.state.VoidNamespaceSerializer;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.streaming.api.operators.AbstractStreamOperator;
import org.apache.flink.streaming.api.operators.KeyedProcessOperator;
import org.apache.flink.streaming.api.watermark.Watermark;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.KeyedOneInputStreamOperatorTestHarness;
import org.junit.Before;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-231 (live catch-up): the Long job reads the backfill topic into its 24 h memory only. A backfilled sample
 * (historical = true) joins the loop's rolling buffer - or its peer buffer when it is a peer copy - and moves the
 * coverage start back, but never sets a timer: only the live feed decides when a mark fires, and the next live mark
 * sorts, de-duplicates (CHG-062a) and evicts the memory as it always has. The backfill input is always idle, so it
 * never holds the job's clock (the MiniCluster cases, {@link LongBackfillMiniCluster}).
 */
public class LongBackfillCatchUpTest {
    static final String L1 = "L1";
    static final long GRID = 5_000L;                                        // 5 s: 8 640 samples in 12 h
    private static final long MIN = 60_000L;
    private static final long HOUR = 60 * MIN;
    private static final long RETENTION = 24 * HOUR + 10 * MIN;            // the memory's horizon behind the clock
    private static final long DAY = Instant.parse("2026-11-27T00:00:00Z").toEpochMilli();
    private static final String ROLLING = "cplm-rolling-buffer";
    private static final String PEERS = "cplm-peer-buffer";

    private static long at(int hour, int minute) {
        return DAY + hour * HOUR + minute * MIN;
    }

    static CplmNormalizedSample sample(String loop, long ts, boolean historical) {
        int i = (int) ((ts / GRID) % 100_000);
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = loop;
        s.site = "hdpe";
        s.gridSeconds = (int) (GRID / 1000);
        s.eventTsMs = ts;
        s.ingestTsMs = ts + 300;
        s.sp = 50;
        s.pv = 50 + Math.sin(i * 2 * Math.PI / 60.0) * 4;
        s.op = 40 + Math.sin(i * 2 * Math.PI / 60.0 + 0.8) * 3;
        s.mode = "AUTO";
        s.quality = "GOOD";
        s.historical = historical;
        return s;
    }

    private static CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction longFn() {
        return new CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction(new EvidencePolicy(EvidencePolicy.Mode.NONE));
    }

    private static KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> harness()
            throws Exception {
        return harness(longFn());
    }

    private static KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> harness(
            CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction fn) throws Exception {
        KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h =
                new KeyedOneInputStreamOperatorTestHarness<>(new KeyedProcessOperator<>(fn), CplmPeerFanoutSupport::windowKey, Types.STRING);
        h.setStateBackend(new HashMapStateBackend());
        h.open();
        return h;
    }

    /** Live samples on the grid over {@code [from, to)}, the watermark following each one unless {@code holdWatermark}. */
    private static void live(KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, ?> h, long from, long to,
                             boolean holdWatermark) throws Exception {
        for (long ts = from; ts < to; ts += GRID) {
            h.processElement(new StreamRecord<>(sample(L1, ts, false), ts));
            if (!holdWatermark) h.processWatermark(new Watermark(ts - 1));
        }
    }

    private static void live(KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, ?> h, long from, long to)
            throws Exception {
        live(h, from, to, false);
    }

    /** Backfilled samples over {@code [from, to)}: the backfill input never moves the watermark. */
    private static void backfill(KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, ?> h, long from, long to)
            throws Exception {
        for (long ts = from; ts < to; ts += GRID) h.processElement(new StreamRecord<>(sample(L1, ts, true), ts));
    }

    private static KeyedStateBackend<String> backend(KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, ?> h,
                                                     String key) {
        KeyedStateBackend<String> b = ((AbstractStreamOperator<?>) h.getOperator()).getKeyedStateBackend();
        b.setCurrentKey(key);
        return b;
    }

    /** The Long function's list state {@code name} for {@code key}, read from the keyed state backend. */
    private static List<CplmNormalizedSample> buffer(KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, ?> h,
                                                     String name, String key) throws Exception {
        ListState<CplmNormalizedSample> st = backend(h, key).getPartitionedState(VoidNamespace.INSTANCE,
                VoidNamespaceSerializer.INSTANCE, new ListStateDescriptor<>(name, TypeInformation.of(CplmNormalizedSample.class)));
        List<CplmNormalizedSample> out = new ArrayList<>();
        Iterable<CplmNormalizedSample> it = st.get();
        if (it != null) for (CplmNormalizedSample s : it) out.add(s);
        return out;
    }

    private static Long coverage(KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, ?> h, String key) throws Exception {
        ValueState<Long> st = backend(h, key).getPartitionedState(VoidNamespace.INSTANCE, VoidNamespaceSerializer.INSTANCE,
                new ValueStateDescriptor<>("cplm-buffer-coverage-from-ms", Long.class));
        return st.value();
    }

    private static CplmLongDiagnosticsResult result(List<CplmLongDiagnosticsResult> out, String kind, long windowEnd) {
        for (CplmLongDiagnosticsResult r : out) if (kind.equals(r.windowKind) && r.windowEndMs == windowEnd) return r;
        throw new AssertionError("no " + kind + " result ending " + Instant.ofEpochMilli(windowEnd));
    }

    private static int countAt(List<CplmNormalizedSample> buffer, long ts) {
        int n = 0;
        for (CplmNormalizedSample s : buffer) if (s.eventTsMs == ts) n++;
        return n;
    }

    @Before
    public void reset() {
        LongBackfillMiniCluster.reset();
    }

    @Test
    public void historical_sample_registers_no_timer() throws Exception {
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness()) {
            h.processElement(new StreamRecord<>(sample(L1, at(9, 0), true), at(9, 0)));
            CplmNormalizedSample peer = sample("L2", at(9, 0), true).peerCopy(L1);   // a backfilled peer copy for L1
            h.processElement(new StreamRecord<>(peer, at(9, 0)));

            assertEquals("a backfilled sample (own or peer copy) sets no timer", 0, h.numEventTimeTimers());
            assertEquals("the own sample is in the rolling buffer", 1, buffer(h, ROLLING, L1).size());
            assertEquals("the peer copy is in the peer buffer", 1, buffer(h, PEERS, L1).size());
            assertEquals("the coverage start is updated", Long.valueOf(at(9, 0)), coverage(h, L1));

            // the live feed still sets the 15-minute mark (and the harness counts timers)
            h.processElement(new StreamRecord<>(sample(L1, at(12, 0), false), at(12, 0)));
            assertEquals(1, h.numEventTimeTimers());
            assertEquals("a newer live sample keeps the backfilled coverage start", Long.valueOf(at(9, 0)), coverage(h, L1));
            assertTrue(h.extractOutputValues().isEmpty());
        }
    }

    @Test
    public void historical_samples_count_in_next_mark_windows() throws Exception {
        // scenario 1: the live feed stops at 07:00 and returns at 12:00; the backfill of 07:00-12:00 lands after 16:00
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness()) {
            live(h, at(4, 0), at(7, 0));
            live(h, at(12, 0), at(16, 0));
            h.processWatermark(new Watermark(at(16, 0)));                 // the 16:00 mark, before the backfill
            int timers = h.numEventTimeTimers();
            backfill(h, at(7, 0), at(12, 0));
            assertEquals("backfilled samples set no timer", timers, h.numEventTimeTimers());
            h.processWatermark(new Watermark(at(16, 15)));                // the next live mark

            List<CplmLongDiagnosticsResult> out = h.extractOutputValues();
            CplmLongDiagnosticsResult before = result(out, "12h", at(16, 0));
            CplmLongDiagnosticsResult after = result(out, "12h", at(16, 15));
            assertTrue("the 16:00 window still has the hole: " + before.sampleCount, before.sampleCount < 0.95 * 8640);
            assertTrue("the 16:15 window holds the backfilled hours: " + after.sampleCount, after.sampleCount >= 0.95 * 8640);
            assertFalse("the 16:15 window is not a refill window", after.warmingUp);
        }
    }

    @Test
    public void historical_older_than_horizon_is_evicted_at_next_mark() throws Exception {
        // the live clock lags its samples (15:00 while they reach 16:00): a backfilled sample within 24 h 10 min of that
        // clock passes the arrival check, and the next mark (15:15) evicts it because it is past the mark's own horizon
        long clock = at(15, 0);
        long mark = at(15, 15);
        long horizon = mark - RETENTION;
        long pastNextMark = clock - RETENTION + MIN;
        long inside = mark - 20 * HOUR;
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness()) {
            live(h, at(14, 0), at(16, 0), true);
            h.processWatermark(new Watermark(clock));
            int timers = h.numEventTimeTimers();
            backfill(h, pastNextMark, pastNextMark + 10 * GRID);
            backfill(h, inside, inside + GRID);
            assertEquals(timers, h.numEventTimeTimers());
            assertEquals("buffered until the next mark", 10, countOlderThan(buffer(h, ROLLING, L1), horizon));

            h.processWatermark(new Watermark(mark));
            List<CplmNormalizedSample> after = buffer(h, ROLLING, L1);
            assertEquals("the next mark evicts what is past its horizon", 0, countOlderThan(after, horizon));
            assertEquals("a backfilled sample inside the horizon stays", 1, countAt(after, inside));
            assertEquals("the live samples stay", 2 * 720, after.size() - 1);
        }
    }

    @Test
    public void historical_older_than_horizon_is_dropped_on_arrival_and_does_not_move_coverage() throws Exception {
        CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction fn = longFn();
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness(fn)) {
            live(h, at(14, 0), at(16, 0));
            long clock = at(16, 0) - GRID - 1;                                // the live clock after the last sample
            long tooOld = clock - RETENTION - MIN;
            int timers = h.numEventTimeTimers();
            backfill(h, tooOld - 9 * GRID, tooOld + GRID);                     // 10 samples past the horizon
            h.processElement(new StreamRecord<>(sample("L2", tooOld, true).peerCopy(L1), tooOld));   // and an old peer copy

            assertEquals("past the horizon: not buffered", 2 * 720, buffer(h, ROLLING, L1).size());
            assertEquals("an old backfilled peer copy is not buffered either", 0, buffer(h, PEERS, L1).size());
            assertEquals("the coverage start stays at the first live sample", Long.valueOf(at(14, 0)), coverage(h, L1));
            assertEquals(timers, h.numEventTimeTimers());
            assertEquals("counted in backfillSamplesTooOld", 11, fn.tooOldDropped());

            long inside = clock - RETENTION + MIN;                            // inside the horizon: kept, coverage moves back
            backfill(h, inside, inside + GRID);
            assertEquals(2 * 720 + 1, buffer(h, ROLLING, L1).size());
            assertEquals(Long.valueOf(inside), coverage(h, L1));
            assertEquals(11, fn.tooOldDropped());
        }
    }

    @Test
    public void historical_older_than_horizon_before_the_first_watermark_is_buffered() throws Exception {
        // the documented limitation: before the first live watermark (a fresh start) the horizon is unknown, so an old
        // backfilled sample is still buffered and moves the coverage start back until the first mark evicts it
        CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction fn = longFn();
        long old = at(16, 0) - 30 * HOUR;
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness(fn)) {
            h.processElement(new StreamRecord<>(sample(L1, old, true), old));
            assertEquals(1, buffer(h, ROLLING, L1).size());
            assertEquals(Long.valueOf(old), coverage(h, L1));
            assertEquals(0, h.numEventTimeTimers());
            assertEquals(0, fn.tooOldDropped());
        }
    }

    private static int countOlderThan(List<CplmNormalizedSample> buffer, long ts) {
        int n = 0;
        for (CplmNormalizedSample s : buffer) if (s.eventTsMs < ts) n++;
        return n;
    }

    @Test
    public void same_timestamp_live_and_historical_kept_once() throws Exception {
        long mark = at(16, 0);
        long x = at(15, 30);
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness()) {
            live(h, at(15, 0), mark);
            CplmNormalizedSample repeat = sample(L1, x, true);
            repeat.pv = 999;
            h.processElement(new StreamRecord<>(repeat, x));
            assertEquals(2, countAt(buffer(h, ROLLING, L1), x));

            h.processWatermark(new Watermark(mark));
            List<CplmNormalizedSample> after = buffer(h, ROLLING, L1);
            assertEquals("one sample per timestamp after the mark (CHG-062a)", 1, countAt(after, x));
            for (CplmNormalizedSample s : after) {
                if (s.eventTsMs == x) assertFalse("the first arrival - the live sample - is the one kept", s.historical);
            }
            assertEquals(720, result(h.extractOutputValues(), "4h", mark).sampleCount);
        }
    }

    @Test(timeout = 180_000)
    public void backfill_input_does_not_hold_watermark() throws Exception {
        long t = at(12, 0);                                               // T: the mark under test
        // live L1 from T - 1 h without end, starting once 50 backfill records are out; the backfill (T - 10 h to
        // T - 5 h, cycling) keeps emitting for the whole run
        JobClient job = LongBackfillMiniCluster.start(L1, Long.MAX_VALUE - 1, t - 10 * HOUR, 3_600, t - HOUR, 50,
                new CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction(new EvidencePolicy(EvidencePolicy.Mode.NONE)));
        try {
            String mark = LongBackfillMiniCluster.awaitMark(
                    m -> m[0].equals(L1) && m[1].equals("12h") && Long.parseLong(m[2]) == t, 90_000);
            long sentAtMark = LongBackfillMiniCluster.BACKFILL_SENT.get();
            assertNotNull("the live watermark reached T and the mark at T was emitted while the backfill kept emitting", mark);
            assertTrue("backfilled samples were in the memory at T (live alone is 720): " + mark,
                    Integer.parseInt(mark.split("\\|")[3]) > 720);
            assertTrue("the backfill source was still emitting after the mark",
                    LongBackfillMiniCluster.await(LongBackfillMiniCluster.BACKFILL_SENT, sentAtMark + 20, 10_000));
        } finally {
            LongBackfillMiniCluster.stop(job);
        }
    }

    @Test(timeout = 180_000)
    public void no_marks_from_backfill_alone() throws Exception {
        // loop L9's live input is idle: it gets 400 backfilled samples only, while L1's live feed moves the job's clock
        // past every mark those samples could set. A timer set by a backfilled sample would fire and emit for L9.
        long t = at(12, 0);
        JobClient job = LongBackfillMiniCluster.start("L9", 400, t - 6 * HOUR, 400, t - HOUR, 0, new LongBackfillMiniCluster.Probe());
        try {
            assertTrue("every backfilled sample reached the Long function",
                    LongBackfillMiniCluster.await(LongBackfillMiniCluster.HIST_SEEN, 400, 90_000));
            long clock = LongBackfillMiniCluster.WM_AT_LAST_HIST.get();
            long target = clock == Long.MIN_VALUE ? Long.MIN_VALUE : clock + 30 * MIN;
            String passed = LongBackfillMiniCluster.awaitMark(m -> m[0].equals(L1) && Long.parseLong(m[2]) >= target, 90_000);
            assertNotNull("the live clock moved past every mark the backfilled samples could have set", passed);
            for (String m : LongBackfillMiniCluster.MARKS) {
                assertFalse("no mark for a loop fed only by the backfill: " + m, m.startsWith("L9|"));
            }
        } finally {
            LongBackfillMiniCluster.stop(job);
        }
    }
}
