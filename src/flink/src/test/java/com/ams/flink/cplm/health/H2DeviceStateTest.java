package com.ams.flink.cplm.health;

import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.health.H2Fixtures.HOUR;
import static com.ams.flink.cplm.health.H2Fixtures.LOOP;
import static com.ams.flink.cplm.health.H2Fixtures.M;
import static com.ams.flink.cplm.health.H2Fixtures.MIN;
import static com.ams.flink.cplm.health.H2Fixtures.T0;
import static com.ams.flink.cplm.health.H2Fixtures.prm;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

/**
 * Loop types H2 (CHG-300): the device side. Faults 2 and 3 of the analysis (section 8.5), the PRM ordering rule (cplm-api
 * PrmStateRule: corrected observed time, not arrival), code 30 "No comm" (keep the last real state, never F, an F after it
 * is never hidden) and no STALE for the change-only PRM producer (H1 hooks 2 and 3).
 */
public class H2DeviceStateTest {
    private static final String TT = "TT-10401";

    private static HealthInterval twoDiagnostics(List<String> whole, List<String> other, String otherVariable) {
        HealthInterval i = new HealthInterval();
        i.deviceId = TT; i.fromMs = T0; i.collectionState = "VERIFIED"; i.stateComplete = true; i.measurementImpact = "INVALID";
        i.activeFlags = new ArrayList<>(Arrays.asList("F", "M"));
        i.affectedVariableIds = new ArrayList<>(Collections.singletonList(otherVariable));
        i.diagnostics.add(new HealthInterval.DiagnosticFlags(whole, Collections.emptyList(), "INVALID"));
        i.diagnostics.add(new HealthInterval.DiagnosticFlags(other, Collections.singletonList(otherVariable), "VALID"));
        return i;
    }

    @Test
    public void fault2_aWholeDeviceFailureIsNotCancelledByASecondDiagnosticOnAnotherVariable() {
        HealthInterval i = twoDiagnostics(Collections.singletonList("F"), Collections.singletonList("M"), "SV2_TEMPERATURE");
        // the old pooled reading (no per-diagnostic list): F + "affects SV2 only" = independent variable = healthy
        HealthInterval pooled = i.copy();
        pooled.diagnostics.clear();
        pooled.measurementImpact = "VALID";
        assertEquals("the fault, as the pooled row reads it", "ELIGIBLE",
                HealthEligibilityPolicy.evaluate(pooled, LOOP + ".PV", "PV").eligibility);
        // per diagnostic: the whole-device F reaches the PV
        HealthEligibilityPolicy.Result r = HealthEligibilityPolicy.evaluate(i, LOOP + ".PV", "PV");
        assertEquals("INELIGIBLE", r.eligibility);
        assertEquals("F_AFFECTS_SIGNAL", r.reason);
    }

    @Test
    public void fault2_theStateMachineKeepsEachDiagnosticApart() {
        HealthObservation o = prm(TT, T0, 1, "F");
        o.producerId = "instr-gw";                                    // a heartbeat producer: the normal path
        o.activeFlags.add("M");
        HealthObservation.Diagnostic d = new HealthObservation.Diagnostic();
        d.diagnosticId = "d2"; d.flags = new ArrayList<>(Collections.singletonList("M"));
        d.affectedVariableIds = new ArrayList<>(Collections.singletonList("SV2_TEMPERATURE")); d.measurementImpact = "VALID";
        o.diagnostics.add(d);
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(o, T0 + 1000);
        HealthInterval cur = m.current();
        assertEquals(2, cur.diagnostics.size());
        assertTrue(cur.diagnostics.get(0).affectedVariableIds.isEmpty());
        assertEquals("INELIGIBLE", HealthEligibilityPolicy.evaluate(cur, LOOP + ".PV").eligibility);
        // and the per-diagnostic list survives the DEVICE_INTERVAL record the bounded jobs read back (H2.5)
        HealthInterval back = HealthHistory.deviceInterval(LoopHealthContext.deviceInterval(M, cur, "OPEN", T0));
        assertNotNull(back);
        assertEquals(2, back.diagnostics.size());
        assertEquals("INELIGIBLE", HealthEligibilityPolicy.evaluate(back, LOOP + ".PV").eligibility);
    }

    @Test
    public void fault3_anUnknownDeviceOutputDoesNotReadHealthy() {
        HealthInterval i = new HealthInterval();
        i.deviceId = TT; i.fromMs = T0; i.collectionState = "VERIFIED"; i.stateComplete = true; i.measurementImpact = "VALID";
        i.activeFlags = new ArrayList<>(Collections.singletonList("F"));
        i.affectedVariableIds = new ArrayList<>(Collections.singletonList("SENSOR_2"));   // a name CPA cannot place
        assertEquals("unknown output: counts", "INELIGIBLE", HealthEligibilityPolicy.evaluate(i, LOOP + ".PV").eligibility);
        // another signal of the same loop named: genuinely independent
        i.affectedVariableIds = new ArrayList<>(Collections.singletonList(LOOP + ".OP"));
        assertEquals("ELIGIBLE", HealthEligibilityPolicy.evaluate(i, LOOP + ".PV").eligibility);
        // the link names the output it reads: only that output counts
        i.affectedVariableIds = new ArrayList<>(Collections.singletonList("SENSOR_2"));
        assertEquals("ELIGIBLE", HealthEligibilityPolicy.evaluate(i, LOOP + ".PV", "SENSOR_1").eligibility);
        assertEquals("INELIGIBLE", HealthEligibilityPolicy.evaluate(i, LOOP + ".PV", "SENSOR_2").eligibility);
    }

    @Test
    public void prmRows_areOrderedByCorrectedTime_notArrival() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(prm(TT, T0 + 2 * HOUR, 10, "OK"), T0 + 2 * HOUR);
        // arrives later, sequence higher, but its corrected start is older: the live state stays OK
        assertTrue(m.apply(prm(TT, T0 + HOUR, 11, "F"), T0 + 3 * HOUR).isEmpty());
        assertEquals(HealthInterval.NO_ACTIVE_DIAGNOSTIC, m.current().healthStateId);
        // a LOWER arrival sequence with a newer corrected time is applied (arrival order is not the rule)
        List<DeviceStateMachine.Transition> t = m.apply(prm(TT, T0 + 4 * HOUR, 5, "F"), T0 + 4 * HOUR);
        assertEquals(2, t.size());
        assertEquals(Collections.singletonList("F"), m.current().activeFlags);
        assertEquals(T0 + 4 * HOUR, m.current().fromMs);
    }

    @Test
    public void code30_keepsTheLastRealState_andAnFAfterItIsShown() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(prm(TT, T0, 1, "S"), T0);
        m.apply(prm(TT, T0 + HOUR, 2, null), T0 + HOUR);                       // code 30
        HealthInterval nc = m.current();
        assertTrue(nc.noComm);
        assertEquals(Long.valueOf(T0 + HOUR), nc.noCommSinceMs);
        assertEquals("the last real state's flags", Collections.singletonList("S"), nc.activeFlags);
        assertEquals("VERIFIED", nc.collectionState);
        assertEquals("never F: the S effect stays", "LIMITED", HealthEligibilityPolicy.evaluate(nc, LOOP + ".PV").eligibility);
        // a second comm-loss row changes nothing (the first mark's time is kept)
        assertTrue(m.apply(prm(TT, T0 + 2 * HOUR, 3, null), T0 + 2 * HOUR).isEmpty());
        // an F after the comm loss is never hidden
        m.apply(prm(TT, T0 + 3 * HOUR, 4, "F"), T0 + 3 * HOUR);
        assertFalse(m.current().noComm);
        assertEquals("INELIGIBLE", HealthEligibilityPolicy.evaluate(m.current(), LOOP + ".PV").eligibility);
    }

    @Test
    public void code30_onAHealthyDeviceReadsAsTheHealthyStateWithTheMark() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(prm(TT, T0, 1, "OK"), T0);
        m.apply(prm(TT, T0 + HOUR, 2, null), T0 + HOUR);
        assertTrue(m.current().noComm);
        assertEquals("ELIGIBLE", HealthEligibilityPolicy.evaluate(m.current(), LOOP + ".PV").eligibility);
        // a real row older than the comm loss keeps the mark
        m.apply(prm(TT, T0 + 30 * MIN, 3, "M"), T0 + 2 * HOUR);
        assertTrue(m.current().noComm);
    }

    @Test
    public void prmProducer_isNeverMarkedStale_otherProducersStillAre() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(prm(TT, T0, 1, "OK"), T0);
        assertTrue("3 days of silence: no STALE for PRM", m.onTimer(T0 + 3 * 24 * HOUR + MIN).isEmpty());
        assertTrue("a source OFFLINE would never clear on a change-only feed: PRM uses code 30", m.sourceOffline(T0 + HOUR).isEmpty());
        assertEquals("VERIFIED", m.current().collectionState);
        assertTrue(m.current().changeOnly);

        // the same row from a producer that is not change-only expires as before
        HealthObservation o = prm(TT, T0, 1, "OK");
        o.producerId = "instr-gw";
        o.scanIntervalS = 30;
        DeviceStateMachine g = new DeviceStateMachine(2 * MIN);
        g.apply(o, T0 + 1000);
        assertEquals(2, g.onTimer(T0 + 3 * MIN).size());
        assertEquals("STALE", g.current().collectionState);
        assertEquals(2, g.sourceOffline(T0 + 4 * MIN).size());

        // the producer list is a job argument: an empty list makes PRM rows follow the old rules
        DeviceStateMachine strict = new DeviceStateMachine(2 * MIN, Collections.emptyList());
        strict.apply(prm(TT, T0, 1, "OK"), T0 + 1000);
        assertFalse(strict.current().changeOnly);
    }
}
