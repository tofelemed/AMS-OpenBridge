package com.ams.flink.cplm.health;

import org.junit.Test;

import java.util.ArrayList;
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
import static com.ams.flink.cplm.health.H2Fixtures.of;
import static com.ams.flink.cplm.health.H2Fixtures.prm;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * R02 review, workstream C (CHG-412, H8; R02 14-15): health is evaluated at event time. A late event of a replaced device
 * belongs to that device's historical interval (T32); a bounded recalculation reads the health valid at the window's own
 * time from the published intervals, never "stale because it runs today". The state machine's own event-time freshness
 * (T30, T31) is in {@link DeviceStateMachineTest}.
 */
public class R02TemporalHealthTest {
    private static final long START = T0 + 24 * HOUR;

    /** T32 / R02 15: device A until 12:00, B from 12:00; at 12:02 an A failure stamped 11:59 arrives. */
    @Test
    public void t32_aLateEventOfAReplacedDeviceBelongsToItsOwnInterval() {
        long swap = START + 6 * HOUR;
        LoopBindings lb = bindings(LOOP, of(binding("a", "PV", "PRIMARY", "TT-A", T0, swap, null),
                binding("b", "PV", "PRIMARY", "TT-B", swap, null, null)), HealthModes.ENFORCE, T0);
        DeviceStateMachine a = new DeviceStateMachine(2 * MIN);
        a.apply(prm("TT-A", T0, 1, "OK"), T0);
        List<DeviceStateMachine.Transition> late = a.apply(prm("TT-A", swap - MIN, 2, "F"), swap + 2 * MIN);
        assertEquals("closes OK, opens F at its observed time", 2, late.size());
        assertEquals(swap - MIN, late.get(1).interval.fromMs);

        // the context job renders each transition for the bindings of THAT device only, clipped to the link
        List<LoopHealthContextRecord> records = new ArrayList<>();
        for (DeviceStateMachine.Transition t : late) {
            for (String json : CplmInstrumentContextJob.ContextFn.lanesFor(lb, t, swap + 2 * MIN, swap + 2 * MIN)) {
                LoopHealthContextRecord r = LoopHealthContextRecord.fromJson(json);
                assertEquals("never on B's link", "a", r.bindingId);
                records.add(r);
            }
        }
        LoopHealthContextRecord f = records.get(records.size() - 1);
        assertEquals("INELIGIBLE", f.eligibility);
        assertEquals("clipped to A's link", Long.valueOf(swap), f.toMs);
        records.add(lane(lb, 1, interval("TT-B", "OK", swap, null), swap));

        HealthTimeline t = HealthTimeline.of(records);
        HealthMask before = t.mask("PV", swap - HOUR, swap);
        assertEquals("A's historical interval is affected", MIN, before.excludedMs());
        assertEquals("TT-A", before.excluded.get(0).deviceId);
        assertFalse("B is not falsely failed", t.mask("PV", swap, swap + HOUR).any());
        assertEquals(1.0, t.shares(swap, swap + HOUR).get("PV").healthy, 1e-9);
    }

    /** H8: a recalculation judges health at the window's own time from the intervals the live job published. */
    @Test
    public void h8_aRecalculationReadsTheHealthValidThen() {
        // a heartbeat source (not change-only): the live job wrote VERIFIED until its own expiry, then STALE
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        HealthObservation o = prm("TT-1", START, 1, "OK");
        o.producerId = "instr-gw";
        o.scanIntervalS = 30;
        List<String> published = new ArrayList<>();
        for (DeviceStateMachine.Transition t : m.apply(o, START + 1000)) published.add(LoopHealthContext.deviceInterval(M, t.interval, t.kind, START));
        for (DeviceStateMachine.Transition t : m.onTimer(START + HOUR)) published.add(LoopHealthContext.deviceInterval(M, t.interval, t.kind, START + HOUR));
        LoopBindings lb = bindings(LOOP, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null)), HealthModes.ENFORCE, T0);
        Map<String, List<HealthInterval>> devices = HealthHistory.devices(published);
        HealthTimeline t = HealthHistory.timeline(lb, devices);
        // recalculated much later: the verified minutes read healthy, the time after the real expiry reads stale (limited)
        assertEquals(1.0, t.shares(START, START + MIN).get("PV").healthy, 1e-9);
        LaneShare after = t.shares(START + 10 * MIN, START + 20 * MIN).get("PV");
        assertEquals(1.0, after.limited, 1e-9);
        assertEquals(LoopHealthContext.FRESHNESS_OBSERVATION_AGE, after.freshnessBasis);
        // the STALE boundary is the event-time expiry (verified + 2 min), not the time the timer ran
        assertEquals(0.0, t.shares(START + 2 * MIN - 1000, START + 2 * MIN).get("PV").limited, 1e-9);
        assertTrue(t.shares(START + 2 * MIN + 1, START + 3 * MIN).get("PV").limited > 0.99);
    }
}
