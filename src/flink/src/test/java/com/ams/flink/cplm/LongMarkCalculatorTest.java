package com.ams.flink.cplm;

import com.ams.flink.cplm.evidence.EvidencePolicy;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.streaming.api.operators.KeyedProcessOperator;
import org.apache.flink.streaming.api.watermark.Watermark;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.KeyedOneInputStreamOperatorTestHarness;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Comparator;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-232: the Long job's calculation for one 15-minute mark is {@link LongMarkCalculator#compute}, the same code the
 * bounded recalculation job calls. The real process function's output (through a harness) equals direct calls on the
 * same memory: the loop's own samples and its peers' copies, evicted and de-duplicated, then sorted by time the way a
 * bounded run reads them. The scenario has repeated timestamps, peers, a gap and the gap's hours arriving late from
 * the backfill (out of time order), so the live buffer's arrival order and the sorted input really differ.
 */
public class LongMarkCalculatorTest {
    private static final String L1 = "L1";
    private static final long MIN = 60_000L;
    private static final long HOUR = 60 * MIN;
    private static final long GRID = 2 * MIN;                                // 2 min keeps 26 h of marks cheap
    private static final long RETENTION = 24 * HOUR + 10 * MIN;             // the memory's horizon behind a mark
    private static final long DAY = Instant.parse("2026-11-20T00:00:00Z").toEpochMilli();
    private static final long GAP_FROM = DAY + 14 * HOUR;
    private static final long GAP_TO = DAY + 16 * HOUR + 30 * MIN;
    private static final long BACKFILL_AT = DAY + 20 * HOUR;
    private static final List<String> PEERS = Arrays.asList("P1", "P2");
    /** Final review C (M2): the digest of the operator's output over {@link #scenario()} (see FrozenOutput). */
    private static final String LONG_OUTPUT_SHA256 = "5f38d6bbc5df3861abd9123d4d79fcf318de451ccc82e8d671167f9c868eebc7";

    /** One fed record: a sample and, for a live own sample, the watermark that follows it (null = none). */
    private static final class Event {
        final CplmNormalizedSample s;
        final Long watermark;

        Event(CplmNormalizedSample s, Long watermark) {
            this.s = s;
            this.watermark = watermark;
        }
    }

    private static CplmNormalizedSample sample(String loop, String peerOf, long ts, int phase, boolean historical) {
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = loop;
        s.peerOfLoopId = peerOf;
        s.site = "hdpe";
        s.loopType = "FIC";
        s.gridSeconds = (int) (GRID / 1000);
        s.eventTsMs = ts;
        s.ingestTsMs = ts + 300;
        s.sp = 50;
        s.pv = 50 + Math.sin(phase * 2 * Math.PI / 15.0) * 4;
        s.op = 40 + Math.sin(phase * 2 * Math.PI / 15.0 + 0.8) * 3;
        s.mode = "AUTO";
        s.quality = "GOOD";
        s.historical = historical;
        if (peerOf == null) {
            s.configuredPeers = PEERS;
            s.relationshipRevision = 7;
        }
        return s;
    }

    private static CplmNormalizedSample own(long ts, int phase, boolean historical) {
        return sample(L1, null, ts, phase, historical);
    }

    private static CplmNormalizedSample peer(String peer, long ts, int phase) {
        return sample(peer, L1, ts, phase, false);
    }

    /** The scenario, built fresh for each side so the harness and the direct calls never share an instance. */
    private static List<Event> scenario() {
        List<Event> ev = new ArrayList<>();
        boolean backfilled = false;
        for (long ts = DAY; ts < DAY + 26 * HOUR; ts += GRID) {
            int i = (int) ((ts - DAY) / GRID);
            if (ts < GAP_FROM || ts >= GAP_TO) {
                ev.add(new Event(own(ts, i, false), ts - 1));
                // a repeated timestamp with other values (two sources on one feed): the first one is kept (CHG-062a)
                if (i % 50 == 7) ev.add(new Event(own(ts, i + 4, false), null));
            }
            ev.add(new Event(peer("P1", ts + 30_000L, i + 2), null));
            if (ts >= DAY + 3 * HOUR && ts < DAY + 20 * HOUR) ev.add(new Event(peer("P2", ts + 45_000L, i + 5), null));
            if (i % 70 == 3) ev.add(new Event(peer("P1", ts + 30_000L, i + 9), null));    // a repeated (peer, ts)
            if (!backfilled && ts >= BACKFILL_AT) {
                // the gap's hours arrive late, from the backfill: after the live clock passed them, out of time order
                for (long b = GAP_FROM; b < GAP_TO; b += GRID) ev.add(new Event(own(b, (int) ((b - DAY) / GRID), true), null));
                backfilled = true;
            }
        }
        return ev;
    }

    /** The loop's own memory at {@code mark}: evicted at mark - 24 h 10 min, a repeated timestamp kept once (first arrival), sorted. */
    private static List<CplmNormalizedSample> ownMemory(List<CplmNormalizedSample> fed, long mark) {
        Set<Long> seen = new HashSet<>();
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (CplmNormalizedSample s : fed) {
            if (s.peerOfLoopId == null && s.eventTsMs >= mark - RETENTION && seen.add(s.eventTsMs)) out.add(s);
        }
        out.sort(Comparator.comparingLong(s -> s.eventTsMs));
        return out;
    }

    /** The peers' copies at {@code mark}: same horizon, (peer, timestamp) kept once (first arrival), sorted. */
    private static List<CplmNormalizedSample> peerMemory(List<CplmNormalizedSample> fed, long mark) {
        Set<String> seen = new HashSet<>();
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (CplmNormalizedSample s : fed) {
            if (s.peerOfLoopId != null && s.eventTsMs >= mark - RETENTION && seen.add(s.loopId + "|" + s.eventTsMs)) out.add(s);
        }
        out.sort(Comparator.comparingLong(s -> s.eventTsMs));
        return out;
    }

    /** The coverage start: the oldest own sample the memory has held (no backfilled sample here is past the horizon). */
    private static Long coverage(List<CplmNormalizedSample> fed) {
        Long oldest = null;
        for (CplmNormalizedSample s : fed) {
            if (s.peerOfLoopId == null && (oldest == null || s.eventTsMs < oldest)) oldest = s.eventTsMs;
        }
        return oldest;
    }

    private static KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> harness()
            throws Exception {
        CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction fn =
                new CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction(new EvidencePolicy(EvidencePolicy.Mode.NONE));
        KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h =
                new KeyedOneInputStreamOperatorTestHarness<>(new KeyedProcessOperator<>(fn), CplmPeerFanoutSupport::windowKey, Types.STRING);
        h.setStateBackend(new HashMapStateBackend());
        h.open();
        return h;
    }

    @Test
    public void compute_equals_live_onTimer_output() throws Exception {
        List<Event> forLive = scenario();
        List<Event> forDirect = scenario();
        List<String> live = new ArrayList<>();
        List<String> direct = new ArrayList<>();
        List<CplmNormalizedSample> fed = new ArrayList<>();
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = harness()) {
            int seen = 0;
            for (int k = 0; k < forLive.size(); k++) {
                Event e = forLive.get(k);
                h.processElement(new StreamRecord<>(e.s, e.s.eventTsMs));
                fed.add(forDirect.get(k).s);
                if (e.watermark != null) h.processWatermark(new Watermark(e.watermark));
                List<CplmLongDiagnosticsResult> out = h.extractOutputValues();
                if (out.size() == seen) continue;
                // the marks that fired on this watermark, each over the memory as it was when its timer ran
                Set<Long> marks = new LinkedHashSet<>();
                for (CplmLongDiagnosticsResult r : out.subList(seen, out.size())) {
                    live.add(r.toJson());
                    marks.add(r.windowEndMs);
                }
                for (long mark : marks) {
                    for (CplmLongDiagnosticsResult r : LongMarkCalculator.compute(L1, ownMemory(fed, mark), peerMemory(fed, mark),
                            mark, null, coverage(fed))) {
                        direct.add(r.toJson());
                    }
                }
                seen = out.size();
            }
        }
        assertEquals("as many results", live.size(), direct.size());
        for (int i = 0; i < live.size(); i++) assertEquals("result " + i, live.get(i), direct.get(i));
        // final review C (M2): both sides run compute() now - the frozen output pins the calculation itself
        assertEquals("the Long job's output, frozen (FrozenOutput)", LONG_OUTPUT_SHA256, FrozenOutput.digest(live));

        // the scenario really exercised the paths: many marks, both coverage stamps, the peers, and the late hours counted
        assertTrue("marks emitted: " + live.size(), live.size() > 250);
        assertTrue(live.stream().anyMatch(j -> j.contains("\"warming_up\":true")));
        assertTrue(live.stream().anyMatch(j -> j.contains("\"warming_up\":false")));
        assertTrue("G13 saw the peers", live.stream().anyMatch(j -> j.contains("\"P1\"") && j.contains("\"P2\"")));
        String after = live.stream().filter(j -> j.contains("\"window_kind\":\"12h\"")
                && j.contains("\"windowEndMs\":" + (DAY + 21 * HOUR) + ",")).findFirst().orElseThrow(AssertionError::new);
        assertTrue("the backfilled gap is in the 12 h window at 21:00 (360 samples): " + after.substring(0, 300),
                after.contains("\"sample_count\":360,"));
    }

    @Test
    public void slices_below_min_samples_are_not_emitted() {
        long mark = DAY + 10 * HOUR;
        List<CplmNormalizedSample> own = new ArrayList<>();
        for (int i = LongMarkCalculator.MIN_SAMPLES - 1; i >= 1; i--) own.add(own(mark - i * MIN, i, false));
        assertTrue("31 samples: no slice", LongMarkCalculator.compute(L1, own, new ArrayList<>(), mark, null, null).isEmpty());

        own.add(0, own(mark - LongMarkCalculator.MIN_SAMPLES * MIN, 0, false));
        own.add(own(mark, 99, false));                                     // at the mark: outside [mark - W, mark)
        List<CplmLongDiagnosticsResult> out = LongMarkCalculator.compute(L1, own, new ArrayList<>(), mark, null, null);
        assertEquals(3, out.size());
        String[] kinds = {"4h", "12h", "24h"};
        long[] lengths = {4 * HOUR, 12 * HOUR, 24 * HOUR};
        for (int k = 0; k < 3; k++) {
            CplmLongDiagnosticsResult r = out.get(k);
            assertEquals(kinds[k], r.windowKind);
            assertEquals(mark - lengths[k], r.windowStartMs);
            assertEquals(mark, r.windowEndMs);
            assertEquals(LongMarkCalculator.MIN_SAMPLES, r.sampleCount);
            assertEquals(kinds[k], r.alignedShort.windowKind);
            assertNull("no coverage known: nothing stamped", r.coverageFromMs);
        }

        // a coverage start stamps every slice: the 4 h one opens after it, the 24 h one before it (warming up)
        out = LongMarkCalculator.compute(L1, own, new ArrayList<>(), mark, null, mark - 8 * HOUR);
        assertFalse(out.get(0).warmingUp);
        assertTrue(out.get(2).warmingUp);
        assertEquals(mark - 8 * HOUR, out.get(2).coverageFromMs.longValue());
    }
}
