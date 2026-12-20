package com.ams.flink.cplm;

import com.ams.flink.cplm.evidence.EvidencePolicy;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.checkpoint.OperatorSubtaskState;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.streaming.api.operators.KeyedProcessOperator;
import org.apache.flink.streaming.api.watermark.Watermark;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.KeyedOneInputStreamOperatorTestHarness;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;

/**
 * CHG-444: the Long job lost marks after a restore with a backlog (lab, 19 Dec 2026, marks 22:45 / 23:00).
 *
 * <p>The lab facts this test replays: the job restored ~15 times from checkpoint 1724 (taken 22:26:56Z, before the test
 * feed started at 22:28Z), so every restart re-read the whole feed as a backlog. Flink's Kafka source creates a
 * partition's watermark output only when that partition delivers its first record, so the partition read first drives
 * the clock to its newest sample (minus the out-of-orderness) while partitions not yet read hold nothing back. A loop
 * whose partition comes later then sees its restored mark timer fire on a memory without the backlog, the timer chain
 * skip ahead to the clock, and its samples arrive late: they joined the memory but no mark was ever calculated again
 * for them. Lab result: LTA..LTG (old keys) had no 22:45 / 23:00 records, LT_ loops had 24h-only records without the
 * feed, LTH..LTJ (new keys, no restored timer) were complete.
 */
public class LongRestoreLateMarksTest {
    private static final String A = "LT_A";                     // its partition is read last after the restore
    private static final String B = "LT_B";                     // its partition is read first and drives the clock
    private static final long MIN = 60_000L;
    private static final long HOUR = 60 * MIN;
    private static final long GRID = MIN;
    private static final long DAY = Instant.parse("2026-12-19T00:00:00Z").toEpochMilli();
    private static final long FEED_FROM = DAY + 18 * HOUR;
    private static final long CHECKPOINT_AT = DAY + 22 * HOUR + 26 * MIN;          // the restored checkpoint's position
    private static final long BACKLOG_TO = DAY + 23 * HOUR + 3 * MIN;              // the feed read again as backlog
    private static final long OUT_OF_ORDERNESS = 5 * MIN;
    private static final long END = DAY + 23 * HOUR + 40 * MIN;

    static CplmNormalizedSample sample(String loop, long ts) {
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = loop;
        s.site = "hdpe";
        s.loopType = "FIC";
        s.gridSeconds = (int) (GRID / 1000);
        s.eventTsMs = ts;
        s.ingestTsMs = ts + 300;
        int i = (int) ((ts - DAY) / GRID);
        s.sp = 50;
        s.pv = 50 + Math.sin(i * 2 * Math.PI / 17.0) * 4 + (loop.equals(A) ? 1 : 0);
        s.op = 40 + Math.sin(i * 2 * Math.PI / 17.0 + 0.8) * 3;
        s.mode = "AUTO";
        s.quality = "GOOD";
        return s;
    }

    /** The job before CHG-444: a late sample only joins the memory (its re-calculation is switched off). */
    static final class WithoutRecalc extends CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction {
        WithoutRecalc() {
            super(new EvidencePolicy(EvidencePolicy.Mode.NONE));
        }

        @Override
        void scheduleRecalc(Context ctx, long sampleTs) {
        }
    }

    static KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> harness() throws Exception {
        return harness(false);
    }

    static KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> harness(boolean withoutRecalc)
            throws Exception {
        CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction fn = withoutRecalc ? new WithoutRecalc()
                : new CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction(new EvidencePolicy(EvidencePolicy.Mode.NONE));
        KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h =
                new KeyedOneInputStreamOperatorTestHarness<>(new KeyedProcessOperator<>(fn), CplmPeerFanoutSupport::windowKey, Types.STRING);
        h.setStateBackend(new HashMapStateBackend());
        return h;
    }

    /** Both loops in time order, the clock following each sample: the job before the checkpoint. */
    private static void inOrder(KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h,
                                long from, long to) throws Exception {
        for (long ts = from; ts < to; ts += GRID) {
            h.processElement(new StreamRecord<>(sample(A, ts), ts));
            h.processElement(new StreamRecord<>(sample(B, ts), ts));
            h.processWatermark(new Watermark(ts - OUT_OF_ORDERNESS));
        }
    }

    private static void batch(KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h,
                              String loop, long from, long to) throws Exception {
        for (long ts = from; ts < to; ts += GRID) h.processElement(new StreamRecord<>(sample(loop, ts), ts));
    }

    /** The marks every loop must end up with: one complete record per (loop, mark, kind), over every sample before it. */
    private static Map<String, String> reference(long firstMark, long lastMark) {
        Map<String, String> out = new LinkedHashMap<>();
        for (String loop : new String[]{A, B}) {
            List<CplmNormalizedSample> all = new ArrayList<>();
            for (long ts = FEED_FROM; ts < END; ts += GRID) all.add(sample(loop, ts));
            for (long mark = firstMark; mark <= lastMark; mark += 15 * MIN) {
                for (CplmLongDiagnosticsResult r : LongMarkCalculator.compute(loop, all, null, mark, null, FEED_FROM)) {
                    out.put(r.loopId + "|" + r.windowEndMs + "|" + r.windowKind, r.toJson());
                }
            }
        }
        return out;
    }

    /** The last record the job emitted per (loop, mark, kind) - what the API keeps (upsert on that key). */
    private static Map<String, String> lastPerMark(List<CplmLongDiagnosticsResult> out) {
        Map<String, String> last = new LinkedHashMap<>();
        for (CplmLongDiagnosticsResult r : out) last.put(r.loopId + "|" + r.windowEndMs + "|" + r.windowKind, r.toJson());
        return last;
    }

    /** The lab's restore replayed; returns the last record per (loop, mark, kind) over both runs of the job. */
    private static Map<String, String> restoreWithBacklog(boolean withoutRecalc) throws Exception {
        OperatorSubtaskState checkpoint;
        List<CplmLongDiagnosticsResult> before;
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness(withoutRecalc)) {
            h.open();
            inOrder(h, FEED_FROM, CHECKPOINT_AT);
            before = new ArrayList<>(h.extractOutputValues());
            checkpoint = h.snapshot(1724L, CHECKPOINT_AT);
        }
        List<CplmLongDiagnosticsResult> after;
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness(withoutRecalc)) {
            h.initializeState(checkpoint);
            h.open();
            // the restart: B's partition is read first, its whole backlog, and drives the clock past the 22:30 / 22:45 marks
            batch(h, B, CHECKPOINT_AT, BACKLOG_TO);
            h.processWatermark(new Watermark(BACKLOG_TO - GRID - OUT_OF_ORDERNESS));
            // then A's partition: every sample of its backlog is late
            batch(h, A, CHECKPOINT_AT, BACKLOG_TO);
            // the feed goes on live for both
            inOrder(h, BACKLOG_TO, END);
            after = new ArrayList<>(h.extractOutputValues());
        }
        List<CplmLongDiagnosticsResult> all = new ArrayList<>(before);
        all.addAll(after);
        return lastPerMark(all);
    }

    private static final long FIRST_MARK = DAY + 22 * HOUR + 30 * MIN, LAST_MARK = DAY + 23 * HOUR + 30 * MIN;

    /** The loss the lab saw, reproduced on the job without the re-calculation: A's 22:45 missing, its 22:30 partial. */
    @Test
    public void without_the_recalculation_the_late_loop_loses_its_marks() throws Exception {
        Map<String, String> last = restoreWithBacklog(true);
        Map<String, String> want = reference(FIRST_MARK, LAST_MARK);
        String a2245 = A + "|" + (DAY + 22 * HOUR + 45 * MIN) + "|4h", a2230 = A + "|" + FIRST_MARK + "|4h";
        assertTrue("A's 22:45 mark is lost", !last.containsKey(a2245));
        assertTrue("A's 22:30 record is there", last.containsKey(a2230));
        assertTrue("but without A's backlog", !want.get(a2230).equals(last.get(a2230)));
        String b2245 = B + "|" + (DAY + 22 * HOUR + 45 * MIN) + "|4h";
        assertEquals("B, read first, is complete", want.get(b2245), last.get(b2245));
    }

    @Test
    public void marks_of_a_loop_read_late_after_a_restore_are_calculated_with_its_backlog() throws Exception {
        Map<String, String> last = restoreWithBacklog(false);
        Map<String, String> want = reference(FIRST_MARK, LAST_MARK);
        assertTrue("the reference has the marks: " + want.size(), want.size() == 2 * 5 * 3);
        for (Map.Entry<String, String> e : want.entrySet()) {
            assertTrue("mark missing after the restore: " + e.getKey(), last.containsKey(e.getKey()));
            assertEquals("the stored record of " + e.getKey() + " holds the loop's backlog", e.getValue(), last.get(e.getKey()));
        }
    }

    @Test
    public void recalc_timer_only_for_a_late_sample_whose_mark_is_not_pending_and_still_complete() {
        long mark = DAY + 22 * HOUR + 30 * MIN, ret = 24 * HOUR + 10 * MIN, horizon = mark - ret;
        long late = mark - 3 * MIN;                                           // own mark 22:30
        assertEquals(Long.valueOf(mark - 1), LongLateMarks.recalcTimer(late, mark + 30 * MIN, mark + 27 * MIN, horizon));
        assertTrue("off the grid", LongLateMarks.isRecalcTimer(mark - 1));
        assertEquals(mark, LongLateMarks.markOf(mark - 1));
        assertTrue("a chain timer is on the grid", !LongLateMarks.isRecalcTimer(mark));
        assertEquals("not late: the mark is ahead of the clock", null, LongLateMarks.recalcTimer(late, mark + 30 * MIN, mark - MIN, horizon));
        assertEquals("the chain's pending timer covers it", null, LongLateMarks.recalcTimer(late, mark, mark + 27 * MIN, horizon));
        assertEquals("no chain yet: the caller starts one", null, LongLateMarks.recalcTimer(late, null, mark + 27 * MIN, horizon));
        assertEquals("its 4 h slice opens before the horizon", null,
                LongLateMarks.recalcTimer(late, mark + 30 * MIN, mark + 27 * MIN, mark - 4 * HOUR + 1));
        assertEquals("stored horizon wins", 7L, LongLateMarks.horizon(7L, mark, ret));
        assertEquals("older state: the chain's last possible firing", mark - 15 * MIN - ret, LongLateMarks.horizon(null, mark, ret));
    }

    @Test
    public void an_in_order_feed_emits_each_mark_once() throws Exception {
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness()) {
            h.open();
            inOrder(h, FEED_FROM, END);
            List<CplmLongDiagnosticsResult> out = h.extractOutputValues();
            Map<String, String> last = lastPerMark(out);
            assertEquals("no mark repeated without a late sample", out.size(), last.size());
            Map<String, String> want = reference(FEED_FROM + 15 * MIN, DAY + 23 * HOUR + 30 * MIN);
            for (Map.Entry<String, String> e : want.entrySet()) assertEquals(e.getKey(), e.getValue(), last.get(e.getKey()));
        }
    }
}
