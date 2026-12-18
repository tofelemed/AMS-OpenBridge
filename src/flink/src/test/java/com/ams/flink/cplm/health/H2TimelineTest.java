package com.ams.flink.cplm.health;

import org.junit.Test;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static com.ams.flink.cplm.health.H2Fixtures.HOUR;
import static com.ams.flink.cplm.health.H2Fixtures.LOOP;
import static com.ams.flink.cplm.health.H2Fixtures.M;
import static com.ams.flink.cplm.health.H2Fixtures.MIN;
import static com.ams.flink.cplm.health.H2Fixtures.T0;
import static com.ams.flink.cplm.health.H2Fixtures.binding;
import static com.ams.flink.cplm.health.H2Fixtures.bindings;
import static com.ams.flink.cplm.health.H2Fixtures.interval;
import static com.ams.flink.cplm.health.H2Fixtures.lane;
import static com.ams.flink.cplm.health.H2Fixtures.list;
import static com.ams.flink.cplm.health.H2Fixtures.of;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * Loop types H2 (CHG-301/302/304/306): the lanes the context job renders, read ACROSS the window. Fault 4 (a replaced
 * device's old fault clears), fault 5 (a late correction does not overwrite the live state), the window weighting (H2.3),
 * the switch timeline (H2.4) and the bounded jobs' rebuild of the same timeline (H2.5).
 */
public class H2TimelineTest {
    private static final long W0 = T0 + 24 * HOUR;               // a 12 h window [W0, W1)
    private static final long W1 = W0 + 12 * HOUR;

    private static LoopBindings pvOnly(String device) {
        return bindings(LOOP, of(binding("b1", "PV", "PRIMARY", device, T0, null, null)));
    }

    @Test
    public void fault4_aReplacedDevicesOldFaultEndsWithItsLink() {
        long swap = W0 + 2 * HOUR;
        LoopBindings lb = bindings(LOOP, of(
                binding("old", "PV", "PRIMARY", "TT-OLD", T0, swap, null),
                binding("new", "PV", "PRIMARY", "TT-NEW", swap, null, null)));
        HealthInterval oldFailed = interval("TT-OLD", "F", T0, null);                 // the old device never cleared
        LoopHealthContextRecord oldLane = lane(lb, 0, oldFailed, T0);
        assertEquals("clipped to the link", Long.valueOf(swap), oldLane.toMs);
        LoopHealthContextRecord newLane = lane(lb, 1, interval("TT-NEW", "OK", swap, null), swap);
        assertNull("no overlap: nothing rendered", lane(lb, 1, interval("TT-NEW", "OK", T0, swap - 1), swap));

        HealthTimeline t = HealthTimeline.of(list(oldLane, newLane));
        LaneShare pv = t.shares(W0, W1).get("PV");
        assertEquals(2.0 / 12, pv.fail, 1e-9);
        assertEquals(10.0 / 12, pv.healthy, 1e-9);
        // the old reading (newest record per role): the old device's open F record stayed and excluded every window
        assertTrue("the fault, read the old way", com.ams.flink.cplm.fusion.HealthLanes.of(
                java.util.Collections.singletonMap("PV", asOld(lane(lb, 0, oldFailed.copy(), T0)))).pvIneligible());
        // the next window holds nothing of the old device
        LaneShare next = t.shares(W1, W1 + 12 * HOUR).get("PV");
        assertEquals(0.0, next.fail, 0.0);
        assertEquals(1.0, next.healthy, 1e-9);
    }

    @Test
    public void fault4_aLinkedDeviceThatNeverReportedIsNotChecked_notHealthy() {
        LoopBindings lb = pvOnly("TT-SILENT");
        LoopHealthContextRecord r = lane(lb, 0, null, T0);
        assertEquals("UNKNOWN", r.eligibility);
        assertEquals("DEVICE_NOT_REPORTED", r.reason);
        LaneShare pv = HealthTimeline.of(list(r)).shares(W0, W1).get("PV");
        assertEquals(1.0, pv.notChecked, 1e-9);
        assertEquals(0.0, pv.healthy, 0.0);
    }

    @Test
    public void fault5_aLateCorrectionOfHistoryDoesNotOverwriteTheLiveState() {
        LoopBindings lb = pvOnly("TT-1");
        LoopHealthContextRecord past = lane(lb, 0, interval("TT-1", "OK", T0, W0 + 6 * HOUR), T0);
        LoopHealthContextRecord live = lane(lb, 0, interval("TT-1", "OK", W0 + 6 * HOUR, null), W0 + 6 * HOUR);
        // the context job's REVISION: the device was F in [W0+1h, W0+3h) after all; it arrives after the live state
        HealthInterval rev = interval("TT-1", "F", W0 + HOUR, W0 + 3 * HOUR);
        rev.revision = 2;
        LoopHealthContextRecord correction = lane(lb, 0, rev, W0 + 8 * HOUR);
        assertFalse("each interval is kept on its own", HealthTimeline.stateKey(correction).equals(HealthTimeline.stateKey(live)));

        // the old reading kept one record per role: the correction, arriving last, replaced the live OK state
        assertTrue("the fault, read the old way", com.ams.flink.cplm.fusion.HealthLanes.of(
                java.util.Collections.singletonMap("PV", asOld(lane(lb, 0, rev, W0 + 8 * HOUR)))).pvIneligible());

        HealthTimeline t = HealthTimeline.of(list(past, live, correction));
        LaneShare pv = t.shares(W0, W1).get("PV");
        assertEquals("the corrected two hours", 2.0 / 12, pv.fail, 1e-9);
        assertEquals(10.0 / 12, pv.healthy, 1e-9);
        // the live state is still the newest: the next window reads healthy
        assertEquals(1.0, t.shares(W1, W1 + 12 * HOUR).get("PV").healthy, 1e-9);
        assertEquals("OK lane shown", "ELIGIBLE", t.newestPerLane(W1, W1 + HOUR).get("PV").eligibility);
    }

    @Test
    public void windowWeighting_aShortFaultIsWeighedByItsDuration() {
        LoopBindings lb = pvOnly("TT-1");
        LoopHealthContextRecord ok = lane(lb, 0, interval("TT-1", "OK", T0, W1 - MIN), T0);
        LoopHealthContextRecord f = lane(lb, 0, interval("TT-1", "F", W1 - MIN, null), W1 - MIN);
        HealthTimeline t = HealthTimeline.of(list(ok, f));
        LaneShare pv = t.shares(W0, W1).get("PV");
        assertEquals("one minute of twelve hours", 1.0 / 720, pv.fail, 1e-12);
        assertTrue(pv.fail < HealthEffects.MATERIAL_SHARE);
        // the newest state alone (the old reading) would have excluded the whole window
        assertEquals("INELIGIBLE", t.newestPerLane(W0, W1).get("PV").eligibility);
        // seven hours of F of twelve blocks
        LoopHealthContextRecord f7 = lane(lb, 0, interval("TT-1", "F", W1 - 7 * HOUR, null), W1 - 7 * HOUR);
        LoopHealthContextRecord ok7 = lane(lb, 0, interval("TT-1", "OK", T0, W1 - 7 * HOUR), T0);
        assertEquals(7.0 / 12, HealthTimeline.of(list(ok7, f7)).shares(W0, W1).get("PV").fail, 1e-9);
    }

    @Test
    public void functionCheck_limited_note_andNoComm_areCountedApart() {
        LoopBindings lb = pvOnly("TT-1");
        long q = 3 * HOUR;
        HealthInterval nc = interval("TT-1", "OK", W0 + 3 * q, null);
        nc.noComm = true;
        nc.noCommSinceMs = W0 + 3 * q;
        HealthTimeline t = HealthTimeline.of(list(
                lane(lb, 0, interval("TT-1", "C", W0, W0 + q), W0),
                lane(lb, 0, interval("TT-1", "S", W0 + q, W0 + 2 * q), W0 + q),
                lane(lb, 0, interval("TT-1", "M", W0 + 2 * q, W0 + 3 * q), W0 + 2 * q),
                lane(lb, 0, nc, W0 + 3 * q)));
        LaneShare pv = t.shares(W0, W1).get("PV");
        assertEquals(0.25, pv.functionCheck, 1e-9);
        assertEquals(0.25, pv.limited, 1e-9);
        assertEquals(0.25, pv.note, 1e-9);
        assertEquals(0.25, pv.healthy, 1e-9);
        assertEquals("the comm-loss mark rides on the healthy state", 0.25, pv.noComm, 1e-9);
        assertEquals(0.0, pv.fail, 0.0);
    }

    @Test
    public void theSwitch_isWatchByDefault_andTheModeAtTheWindowEndCounts() {
        LoopBindings watch = pvOnly("TT-1");
        assertEquals(HealthModes.WATCH, watch.healthMode);
        HealthTimeline w = HealthTimeline.of(list(lane(watch, 0, interval("TT-1", "F", T0, null), T0)));
        assertFalse(w.enforcedAt(W1));

        LoopBindings enforce = bindings(LOOP, of(binding("b1", "PV", "PRIMARY", "TT-1", T0, null, null)),
                HealthModes.WATCH, 0L, HealthModes.ENFORCE, W0 + 6 * HOUR);
        HealthTimeline e = HealthTimeline.of(list(lane(enforce, 0, interval("TT-1", "F", T0, null), T0)));
        assertFalse("before the step", e.enforcedAt(W0 + 5 * HOUR));
        assertTrue(e.enforcedAt(W1));
    }

    @Test
    public void expiry_dropsOnlyClosedLanesOutsideTheHorizon() {
        LoopBindings lb = pvOnly("TT-1");
        LoopHealthContextRecord closed = lane(lb, 0, interval("TT-1", "F", T0, T0 + HOUR), T0);
        LoopHealthContextRecord open = lane(lb, 0, interval("TT-1", "OK", T0 + HOUR, null), T0 + HOUR);
        long newestEnd = T0 + HOUR + HealthTimeline.HORIZON_MS + 1;
        assertTrue(HealthTimeline.expired(closed, newestEnd));
        assertFalse(HealthTimeline.expired(open, newestEnd));
        assertFalse("a pre-H2 record never expires", HealthTimeline.expired(legacy(), newestEnd));
    }

    /** The same record as the pre-H2 context job wrote it (no switch on it, the binding not clipped). */
    private static LoopHealthContextRecord asOld(LoopHealthContextRecord r) {
        r.healthMode = null;
        r.toMs = null;
        return r;
    }

    private static LoopHealthContextRecord legacy() {
        LoopHealthContextRecord r = new LoopHealthContextRecord();
        r.loopId = LOOP; r.role = "PV"; r.eligibility = "LIMITED"; r.hasInterval = true; r.fromMs = T0; r.toMs = T0 + 1;
        return r;
    }

    @Test
    public void preH2Records_keepTheOldReading_andAreIgnoredOnceTheLoopHasH2Lanes() {
        HealthTimeline old = HealthTimeline.of(list(legacy()));
        assertFalse(old.isH2());
        assertEquals("LIMITED", old.legacy().get("PV").eligibility);
        HealthTimeline mixed = HealthTimeline.of(list(legacy(), lane(pvOnly("TT-1"), 0, interval("TT-1", "OK", T0, null), T0)));
        assertTrue(mixed.isH2());
    }

    @Test
    public void h25_theBoundedJobsRebuildTheSameTimelineFromTheTopic() {
        long swap = W0 + 2 * HOUR;
        LoopBindings lb = bindings(LOOP, of(
                binding("old", "PV", "PRIMARY", "TT-OLD", T0, swap, null),
                binding("new", "PV", "PRIMARY", "TT-NEW", swap, null, null),
                binding("vp", "VP", "PRIMARY", "PV-VP", T0, null, null)));
        List<HealthInterval> oldDev = new ArrayList<>();
        oldDev.add(interval("TT-OLD", "OK", T0, W0 + HOUR));
        oldDev.add(interval("TT-OLD", "F", W0 + HOUR, null));
        List<HealthInterval> newDev = Collections.singletonList(interval("TT-NEW", "S", swap + HOUR, null));
        List<String> topic = new ArrayList<>();
        for (HealthInterval i : oldDev) topic.add(LoopHealthContext.deviceInterval(M, i, "OPEN", i.fromMs));
        for (HealthInterval i : newDev) topic.add(LoopHealthContext.deviceInterval(M, i, "OPEN", i.fromMs));
        topic.add("{\"record_kind\":\"LOOP_CONTEXT\"}");
        Map<String, List<HealthInterval>> devices = HealthHistory.devices(topic);
        assertEquals(2, devices.get("TT-OLD").size());

        HealthTimeline rebuilt = HealthHistory.timeline(lb, devices);
        // what the live context job would have published over time
        HealthTimeline live = HealthTimeline.of(list(
                lane(lb, 0, oldDev.get(0), T0), lane(lb, 0, oldDev.get(1), W0 + HOUR),
                lane(lb, 1, null, swap), lane(lb, 1, newDev.get(0), swap + HOUR),
                lane(lb, 2, null, T0)));
        Map<String, LaneShare> a = rebuilt.shares(W0, W1), b = live.shares(W0, W1);
        assertEquals(b.keySet(), a.keySet());
        for (String k : a.keySet()) {
            assertEquals(k, b.get(k).toJson(M.createObjectNode()).toString(), a.get(k).toJson(M.createObjectNode()).toString());
        }
        LaneShare pv = a.get("PV");
        assertEquals(1.0 / 12, pv.healthy, 1e-9);
        assertEquals(1.0 / 12, pv.fail, 1e-9);
        assertEquals("linked, not reported for an hour", 1.0 / 12, pv.notChecked, 1e-9);
        assertEquals(9.0 / 12, pv.limited, 1e-9);
        assertEquals(1.0, a.get("VP").notChecked, 1e-9);
    }

    @Test
    public void h25_aLoopWithoutTheAttributeHasNoTimeline() {
        Map<String, String> params = new HashMap<>();
        assertNull(HealthHistory.timeline(LOOP, params::get, Collections.emptyMap()));
        assertNotNull(HealthTimeline.of(null));
    }
}
