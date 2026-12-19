package com.ams.flink.cplm;

import com.ams.flink.cplm.condition.ConditionEvent;
import com.ams.flink.cplm.fusion.FusionSideInput;
import com.ams.flink.cplm.health.H2Fixtures;
import com.ams.flink.cplm.health.HealthInterval;
import com.ams.flink.cplm.health.HealthModes;
import com.ams.flink.cplm.health.LoopBindings;
import com.ams.flink.cplm.health.LoopHealthContextRecord;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.streaming.api.operators.co.KeyedCoProcessOperator;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.KeyedTwoInputStreamOperatorTestHarness;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;
import java.util.List;

import static com.ams.flink.cplm.health.H2Fixtures.binding;
import static com.ams.flink.cplm.health.H2Fixtures.bindings;
import static com.ams.flink.cplm.health.H2Fixtures.of;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertTrue;

/**
 * Loop types H2.4 (CHG-304): while the switch is WATCH, the Fusion job's verdicts are byte-identical to a loop with no
 * instrument health at all - over FusionStepTest's frozen scenario, through the real operator - and the job still writes
 * the HEALTH_EFFECT records the watch review reads. ENFORCE changes them (the same lanes, applied).
 */
public class H2WatchParityTest {
    private static final String L1 = "L1";
    private static final long T0 = Instant.parse("2026-11-20T00:00:00Z").toEpochMilli();
    private static final long FROM = T0 - 48 * 3_600_000L;

    static final class Run {
        final List<String> verdicts = new ArrayList<>();
        final List<String> effects = new ArrayList<>();
    }

    /** The frozen scenario without its pre-H2 health record (the plant has none), plus {@code lanes} first. */
    private static Run run(List<LoopHealthContextRecord> lanes) throws Exception {
        Run r = new Run();
        try (KeyedTwoInputStreamOperatorTestHarness<String, CplmLongDiagnosticsResult, FusionSideInput, CplmGateResult> h =
                     new KeyedTwoInputStreamOperatorTestHarness<>(new KeyedCoProcessOperator<>(new CplmGateFusionStreamJob.GateFusionProcess()),
                             l -> l.loopId, s -> s.loopId(), Types.STRING)) {
            h.setStateBackend(new HashMapStateBackend());
            h.open();
            for (LoopHealthContextRecord lane : lanes) h.processElement2(new StreamRecord<>(FusionSideInput.of(lane), 0L));
            for (Object o : FusionStepTest.scenario()) {
                if (o instanceof LoopHealthContextRecord) continue;
                if (o instanceof ConditionEvent) h.processElement2(new StreamRecord<>(FusionSideInput.of((ConditionEvent) o), 0L));
                else h.processElement1(new StreamRecord<>((CplmLongDiagnosticsResult) o, ((CplmLongDiagnosticsResult) o).windowEndMs));
            }
            for (CplmGateResult g : h.extractOutputValues()) r.verdicts.add(g.toJson());
            if (h.getSideOutput(CplmGateFusionStreamJob.GateFusionProcess.HEALTH_EFFECTS) != null) {
                for (StreamRecord<String> s : h.getSideOutput(CplmGateFusionStreamJob.GateFusionProcess.HEALTH_EFFECTS)) r.effects.add(s.getValue());
            }
        }
        return r;
    }

    /** The PV transmitter failed and the positioner failed, for the whole scenario. */
    private static List<LoopHealthContextRecord> failedDevices(LoopBindings lb) {
        return devices(lb, "F", "F");
    }

    /** The PV transmitter in {@code pv} and the positioner in {@code vp}, for the whole scenario. */
    private static List<LoopHealthContextRecord> devices(LoopBindings lb, String pvState, String vpState) {
        HealthInterval pv = H2Fixtures.interval("TT-L1", pvState, FROM, null);
        HealthInterval vp = H2Fixtures.interval("ZV-L1", vpState, FROM, null);
        return H2Fixtures.list(H2Fixtures.lane(lb, 0, pv, FROM), H2Fixtures.lane(lb, 1, vp, FROM));
    }

    private static LoopBindings lb(Object... modes) {
        return bindings(L1, of(binding("pv", "PV", "PRIMARY", "TT-L1", FROM, null, null),
                binding("vp", "VP", "PRIMARY", "ZV-L1", FROM, null, null)), modes);
    }

    /** New policy (a failed positioner) under WATCH: byte-identical to no health, and the watch review is written. */
    @Test
    public void watchOnly_isByteIdenticalToNoHealth_throughTheLiveOperator() throws Exception {
        Run none = run(new ArrayList<>());
        Run watch = run(devices(lb(), "OK", "F"));
        assertEquals(10, none.verdicts.size());
        assertEquals("verdict for verdict", none.verdicts, watch.verdicts);
        assertEquals(FrozenOutput.digest(none.verdicts), FrozenOutput.digest(watch.verdicts));
        assertTrue("no loop without a link writes effect records", none.effects.isEmpty());
        assertFalse("the watch review is written", watch.effects.isEmpty());
        for (String e : watch.effects) {
            assertTrue(e.contains("\"applied\":false"));
            assertTrue(e.contains("POSITIONER_FAILED"));
        }
    }

    /**
     * R02 12.3 (CHG-410, H4/H10): watch-only never suspends the exclusion of an unusable (F) or simulated (C) used PV -
     * through the live operator, every window is excluded in WATCH as in ENFORCE, while the positioner stays watch-only.
     */
    @Test
    public void watchOnly_stillExcludesTheUnusableOrSimulatedUsedPv() throws Exception {
        Run none = run(new ArrayList<>());
        for (String pv : new String[]{"F", "C"}) {
            Run watch = run(devices(lb(), pv, "F"));
            assertEquals(none.verdicts.size(), watch.verdicts.size());
            assertNotEquals(pv, none.verdicts, watch.verdicts);
            assertTrue(pv, watch.verdicts.stream().anyMatch(v -> v.contains("EXCLUDED_INSTRUMENT_HEALTH")));
            for (String v : watch.verdicts) {
                assertFalse(pv + ": the positioner rule stays watch-only", v.contains("INSTRUMENT_POSITIONER_FAILED"));
            }
        }
    }

    @Test
    public void enforce_changesTheVerdicts_andSaysSo() throws Exception {
        Run none = run(new ArrayList<>());
        Run enforce = run(failedDevices(lb(HealthModes.ENFORCE, FROM)));
        assertEquals(none.verdicts.size(), enforce.verdicts.size());
        assertNotEquals(none.verdicts, enforce.verdicts);
        assertTrue(enforce.verdicts.stream().anyMatch(v -> v.contains("EXCLUDED_INSTRUMENT_HEALTH")));
        assertFalse(enforce.effects.isEmpty());
        for (String e : enforce.effects) assertTrue(e.contains("\"applied\":true"));
    }

    @Test
    public void aSwitchStepInsideTheScenario_appliesFromTheWindowWhoseEndIsAfterIt() throws Exception {
        long step = T0 + 4 * 3_600_000L + 1;                  // after the windows ending at T0+4h
        Run none = run(new ArrayList<>());
        // CHG-410: a failed PV is excluded in WATCH too (R02 12.3), so the switch is shown on the positioner (new policy)
        Run mixed = run(devices(lb(HealthModes.WATCH, 0L, HealthModes.ENFORCE, step), "OK", "F"));
        List<String> before = new ArrayList<>(), after = new ArrayList<>();
        List<String> noneBefore = new ArrayList<>(), noneAfter = new ArrayList<>();
        for (int i = 0; i < none.verdicts.size(); i++) {
            long end = H2Fixtures.M.readTree(none.verdicts.get(i)).path("windowEndMs").asLong();
            (end < step ? noneBefore : noneAfter).add(none.verdicts.get(i));
            (end < step ? before : after).add(mixed.verdicts.get(i));
        }
        assertFalse(noneBefore.isEmpty());
        assertFalse(noneAfter.isEmpty());
        assertEquals("watched windows: identical", noneBefore, before);
        assertNotEquals("enforced windows: changed", noneAfter, after);
        assertTrue(after.stream().anyMatch(v -> v.contains("INSTRUMENT_POSITIONER_FAILED")));
    }
}
