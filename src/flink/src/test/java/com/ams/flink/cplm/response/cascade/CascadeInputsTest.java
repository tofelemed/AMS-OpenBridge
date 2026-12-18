package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.contract.RoleObservation;
import org.junit.Test;

import java.util.ArrayList;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;

/**
 * CHG-290 / CHG-295 (loop types Phase 3): the partner track (the partner's mode at an instant, 30 s age limit, bounded), the
 * partner fan-out (a loop in no cascade passes through untouched), split range one model per side and the feedforward
 * second-input hook (item 3.5, structure only).
 */
public class CascadeInputsTest {

    static CplmNormalizedSample s(String loop, long ts, String mode) {
        CplmNormalizedSample x = new CplmNormalizedSample();
        x.loopId = loop;
        x.eventTsMs = ts;
        x.mode = mode;
        x.sp = ts / 1000.0;
        x.quality = "GOOD";
        return x;
    }

    @Test
    public void thePartnersModeIsItsNewestSampleAtOrBeforeTheInstantWithin30s() {
        PartnerTrack t = new PartnerTrack();
        t.add(s("FIC1", 10_000, "CAS"));
        t.add(s("FIC1", 30_000, "AUT"));
        t.add(s("FIC1", 20_000, "MAN"));                        // late: kept in time order
        assertEquals(3, t.ts.length);
        assertNull("before the first", t.modeAt("FIC1", 9_999));
        assertEquals("CAS", t.modeAt("FIC1", 15_000));
        assertEquals("MAN", t.modeAt("FIC1", 20_000));
        assertEquals("AUT", t.modeAt("FIC1", 60_000));
        assertNull("older than 30 s", t.modeAt("FIC1", 60_001));
        assertNull("another loop", t.modeAt("FIC9", 30_000));
        t.add(s("FIC1", 30_000, "CAS"));                        // the same instant again: replaced
        assertEquals(3, t.ts.length);
        assertEquals("CAS", t.modeAt("FIC1", 30_000));
        t.add(s("FIC2", 40_000, "AUT"));                        // a new partner restarts the track
        assertEquals(1, t.ts.length);
        assertNull(t.modeAt("FIC1", 40_000));
    }

    @Test
    public void theTrackIsBounded() {
        PartnerTrack t = new PartnerTrack();
        for (int i = 0; i < 1000; i++) t.add(s("FIC1", i * 1000L, "CAS"));
        assertTrue(t.ts.length <= PartnerTrack.CAPACITY);
        assertEquals(999_000L, t.ts[t.ts.length - 1]);
        PartnerTrack slow = new PartnerTrack();
        for (int i = 0; i < 10; i++) slow.add(s("FIC1", i * 60_000L, "CAS"));
        assertTrue("older than the horizon dropped", slow.ts[0] >= 9 * 60_000L - PartnerTrack.HORIZON_MS);
    }

    @Test
    public void aLoopInNoCascadePassesTheFanOutUntouched() {
        List<CplmNormalizedSample> out = new ArrayList<>();
        org.apache.flink.util.Collector<CplmNormalizedSample> c = new org.apache.flink.util.Collector<CplmNormalizedSample>() {
            public void collect(CplmNormalizedSample record) { out.add(record); }
            public void close() { }
        };
        CplmNormalizedSample alone = s("FIC9", 1_000, "AUT");
        new CascadePartnerFanout().flatMap(alone, c);
        assertEquals(1, out.size());
        assertSame("the same object, unchanged", alone, out.get(0));
        assertEquals("FIC9", CascadePartnerFanout.key(alone));
        out.clear();
        CplmNormalizedSample slave = s("FIC1", 1_000, "CAS");
        slave.loopStructure = com.ams.flink.cplm.CplmLoopStructureParser.parse("FIC1", CascadeResponseRulesTest.SLAVE_JSON, null);
        new CascadePartnerFanout().flatMap(slave, c);
        assertEquals(2, out.size());
        assertSame(slave, out.get(0));
        assertEquals("TIC1", out.get(1).peerOfLoopId);
        assertEquals("a copy for the master's key", "TIC1", CascadePartnerFanout.key(out.get(1)));
        assertEquals("FIC1", out.get(1).loopId);
    }

    @Test
    public void splitRangeHasOneModelPerSide() {
        assertEquals(SplitRangeSides.Side.A, SplitRangeSides.sideOf(30, 50, 2));
        assertEquals(SplitRangeSides.Side.B, SplitRangeSides.sideOf(70, 50, 2));
        assertEquals(SplitRangeSides.Side.AT_SPLIT, SplitRangeSides.sideOf(51, 50, 2));
        assertEquals(SplitRangeSides.Side.A, SplitRangeSides.eventSide(new double[] {30, 35, 49}, 50, 2));
        assertEquals(SplitRangeSides.Side.B, SplitRangeSides.eventSide(new double[] {60, 51, 70}, 50, 2));
        assertEquals("an event across the split point is neither side", SplitRangeSides.Side.CROSSED,
                SplitRangeSides.eventSide(new double[] {40, 50, 60}, 50, 2));
        assertEquals(SplitRangeSides.Side.AT_SPLIT, SplitRangeSides.eventSide(new double[] {49.5, 50.5}, 50, 2));
        assertEquals("SIDE_A", SplitRangeSides.holdoutKey(SplitRangeSides.Side.A));
        assertEquals("SIDE_B", SplitRangeSides.holdoutKey(SplitRangeSides.Side.B));
        assertNull(SplitRangeSides.holdoutKey(SplitRangeSides.Side.CROSSED));
    }

    @Test
    public void feedforwardIsASecondInputOnlyOnceItsSignalIsMapped() {
        CplmNormalizedSample x = s("FIC1", 1_000, "AUT");
        assertTrue("not mapped (until Phase 5)", Double.isNaN(FeedforwardInput.value(x)));
        RoleObservation o = new RoleObservation();
        o.role = FeedforwardInput.ROLE;
        o.value = 12.5;
        o.quality = "GOOD";
        x.roles.put(FeedforwardInput.ROLE, o);
        assertEquals(12.5, FeedforwardInput.value(x), 0);
        o.quality = "BAD";
        assertTrue(Double.isNaN(FeedforwardInput.value(x)));
        assertFalse(FeedforwardInput.moved(null, 1));
        assertFalse(FeedforwardInput.moved(new double[] {10, 10.5, Double.NaN}, 1));
        assertTrue(FeedforwardInput.moved(new double[] {10, 12}, 1));
    }
}
