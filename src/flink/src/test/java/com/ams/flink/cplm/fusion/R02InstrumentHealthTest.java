package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.FusionStep;
import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.health.DeviceStateMachine;
import com.ams.flink.cplm.health.H2Fixtures;
import com.ams.flink.cplm.health.HealthEffects;
import com.ams.flink.cplm.health.HealthInterval;
import com.ams.flink.cplm.health.HealthMask;
import com.ams.flink.cplm.health.HealthModes;
import com.ams.flink.cplm.health.HealthObservation;
import com.ams.flink.cplm.health.HealthTimeline;
import com.ams.flink.cplm.health.LaneShare;
import com.ams.flink.cplm.health.LoopBindings;
import com.ams.flink.cplm.health.LoopHealthContext;
import com.ams.flink.cplm.health.LoopHealthContextRecord;
import com.ams.flink.cplm.structure.PairHealthInput;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;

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
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertTrue;

/**
 * R02 review, workstream C (CHG-410..414): instrument health is functional and temporal. The PV a calculation uses loses
 * exactly the time its device made it unusable - F / BAD (H10, T26) or a function check / simulation (H4, E13, T25) - in
 * watch-only too; a diagnostic on an unused function changes nothing (T27); the exact diagnostic is kept and every
 * active condition stays listed; a cascade partner reads interval masks (12.4). The temporal items (H8, T30-T32) are in
 * {@code health.R02TemporalHealthTest} and {@code health.DeviceStateMachineTest}.
 */
public class R02InstrumentHealthTest {
    private static final long END = T0 + 36 * HOUR;
    private static final long START = END - 12 * HOUR;
    private static final String MASTER = "TIC10403", SLAVE = "FIC10401";

    private static LoopBindings pvVp(String mode) {
        return bindings(LOOP, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                binding("vp", "VP", "PRIMARY", "ZV-1", T0, null, null)), mode, T0);
    }

    /** The PV device OK, in {@code state} over [from, to), OK after; the positioner OK throughout. */
    private static HealthTimeline pvState(String mode, String state, long from, long to) {
        LoopBindings lb = pvVp(mode);
        return HealthTimeline.of(list(lane(lb, 0, interval("TT-1", "OK", T0, from), T0),
                lane(lb, 0, interval("TT-1", state, from, to), from), lane(lb, 0, interval("TT-1", "OK", to, null), to),
                lane(lb, 1, interval("ZV-1", "OK", T0, null), T0)));
    }

    private static CplmGateResult fuse(HealthLanes h) {
        return FusionStep.apply(H2FusionEffectsTest.stiction(), null, OpenConditions.none(), h, null).result();
    }

    private static JsonNode lanesJson(HealthLanes h) {
        return h.toJson(M);
    }

    /** T25 / E13: a simulated PV equal to SP earns no zero-error performance credit and no verdict - in WATCH and ENFORCE. */
    @Test
    public void t25_aSimulatedPvEarnsNoPerformanceCredit_inWatchAndInEnforce() {
        CplmGateResult baseline = fuse(HealthLanes.none());
        assertFalse(baseline.diagnosis.startsWith("EXCLUDED_"));
        long from = START + 2 * HOUR, to = START + 3 * HOUR;
        for (String mode : new String[]{HealthModes.WATCH, HealthModes.ENFORCE}) {
            HealthTimeline t = pvState(mode, "C", from, to);
            HealthFusion.Choice c = HealthFusion.choose(t, START, END);
            assertEquals(mode, HealthModes.ENFORCE.equals(mode), c.enforced);
            CplmGateResult r = fuse(c.applied);
            assertEquals(mode, "EXCLUDED_INSTRUMENT_HEALTH", r.diagnosis);
            assertTrue(mode, r.insufficientEvidenceReason.contains("function check or simulation (NE107 C)"));
            assertTrue(mode, r.observabilityFlags.contains("HEALTH_FUNCTION_CHECK"));
            JsonNode mask = lanesJson(c.applied).path("pv_mask");
            assertEquals(1, mask.path("excluded").size());
            assertEquals(HealthMask.FUNCTION_CHECK, mask.path("excluded").get(0).path("condition").asText());
            assertEquals(from, mask.path("excluded").get(0).path("from_ms").asLong());
            assertEquals(to, mask.path("excluded").get(0).path("to_ms").asLong());
            assertEquals(11 * HOUR, mask.path("eligible_ms").asLong());
            // the window before the check keeps its verdict: only the masked time is lost
            assertEquals(mode, baseline.diagnosis, fuse(HealthFusion.choose(t, START - 12 * HOUR, START).applied).diagnosis);
        }
        HealthFusion.Choice watch = HealthFusion.choose(pvState(HealthModes.WATCH, "C", from, to), START, END);
        assertTrue("applied in watch-only: R02 12.3", watch.applied.mandatory);
        assertEquals("only the used PV is applied in watch-only", Collections.singleton("PV"), watch.applied.laneShares().keySet());
    }

    /** H10: an F of one minute in twelve hours removes that minute (no 50 % / 10 % window rule, no "short fault" note). */
    @Test
    public void h10_aShortFOnTheUsedPvRemovesThatInterval_notAWindowShare() {
        long from = START + 6 * HOUR, to = from + MIN;
        HealthTimeline t = pvState(HealthModes.WATCH, "F", from, to);
        HealthMask mask = t.mask("PV", START, END);
        assertEquals(1, mask.excluded.size());
        assertEquals(HealthMask.INVALID, mask.excluded.get(0).condition);
        assertEquals(from, mask.excluded.get(0).fromMs);
        assertEquals(to, mask.excluded.get(0).toMs);
        assertEquals(12 * HOUR - MIN, mask.eligibleMs());
        assertFalse(mask.usableAt(from + 1));
        assertTrue(mask.usableAt(to));

        HealthLanes w = HealthLanes.windowed(t, START, END);
        assertTrue(HealthEffects.effects(w).contains(HealthEffects.WINDOW_EXCLUDED));
        assertFalse("no longer a short-fault note", HealthEffects.effects(w).contains(HealthEffects.SHORT_FAULT));
        CplmGateResult r = fuse(HealthFusion.choose(t, START, END).applied);
        assertEquals("EXCLUDED_INSTRUMENT_HEALTH", r.diagnosis);
        // the windows that do not hold the minute keep their result
        assertEquals(fuse(HealthLanes.none()).diagnosis, fuse(HealthFusion.choose(t, END, END + 12 * HOUR).applied).diagnosis);
    }

    /** R02 12.3: the exact diagnostic is kept, it is never called a physically failed transmitter. */
    @Test
    public void theExactDiagnosticIsKept_andNeverCalledAFailedTransmitter() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(H2Fixtures.prm("TT-1", T0, 1, "OK"), T0);
        HealthObservation f = H2Fixtures.prm("TT-1", START + HOUR, 2, "F");
        f.diagnostics.get(0).nativeCode = "50";
        f.diagnostics.get(0).nativeCategory = "F";
        f.diagnostics.get(0).message = "Sensor failure";
        m.apply(f, START + HOUR);
        LoopBindings lb = pvVp(HealthModes.ENFORCE);
        HealthTimeline t = HealthTimeline.of(list(lane(lb, 0, interval("TT-1", "OK", T0, START + HOUR), T0),
                lane(lb, 0, m.current(), START + HOUR)));
        HealthLanes h = HealthLanes.windowed(t, START, END);
        String reason = HealthEffects.pvReason(h);
        assertTrue(reason, reason.contains("50 (F): Sensor failure"));
        assertTrue(reason, reason.contains("measurement not valid"));
        assertFalse(reason, reason.toLowerCase().contains("failed"));
        assertEquals(Collections.singletonList("50 (F): Sensor failure"), t.mask("PV", START, END).excluded.get(0).diagnostics);
    }

    /** T26 (M advisory + independent BAD) and "multiple active conditions" on the lane and its mask. */
    @Test
    public void t26_mBesideAnIndependentFKeepsTheMask_andBothConditions() {
        HealthInterval both = interval("TT-1", "F", START, null);
        both.activeFlags = new ArrayList<>(Arrays.asList("M", "F"));
        both.diagnostics.add(0, new HealthInterval.DiagnosticFlags(Collections.singletonList("M"), Collections.emptyList(), "VALID"));
        LoopBindings lb = pvVp(HealthModes.ENFORCE);
        HealthTimeline t = HealthTimeline.of(list(lane(lb, 0, interval("TT-1", "OK", T0, START), T0), lane(lb, 0, both, START)));
        HealthMask mask = t.mask("PV", START, END);
        assertEquals(12 * HOUR, mask.excludedMs());
        assertEquals(Arrays.asList("F_AFFECTS_SIGNAL", "M_CONTEXT_ONLY"), mask.excluded.get(0).conditions);
        LaneShare pv = t.shares(START, END).get("PV");
        assertEquals(Arrays.asList("F_AFFECTS_SIGNAL", "M_CONTEXT_ONLY"), pv.conditions);
        assertEquals("EXCLUDED_INSTRUMENT_HEALTH", fuse(HealthFusion.choose(t, START, END).applied).diagnosis);
    }

    /** T27: a function check on a genuinely unused function of the device keeps the dependent gate eligible. */
    @Test
    public void t27_aFunctionCheckOnAnUnusedFunctionChangesNothing() {
        HealthInterval c = interval("TT-1", "C", START, null);
        List<String> other = Collections.singletonList(LOOP + ".TEMP_COMP");
        c.affectedVariableIds = new ArrayList<>(other);
        c.diagnostics.get(0).affectedVariableIds = new ArrayList<>(other);
        LoopBindings lb = pvVp(HealthModes.ENFORCE);
        HealthTimeline t = HealthTimeline.of(list(lane(lb, 0, interval("TT-1", "OK", T0, START), T0), lane(lb, 0, c, START),
                lane(lb, 1, interval("ZV-1", "OK", T0, null), T0)));
        assertFalse(t.mask("PV", START, END).any());
        CplmGateResult r = fuse(HealthFusion.choose(t, START, END).applied);
        CplmGateResult baseline = fuse(HealthLanes.none());
        assertEquals(baseline.diagnosis, r.diagnosis);
        assertEquals(baseline.selectedFamily, r.selectedFamily);
    }

    /** R02 12.4: per-signal interval masks for the cascade rules; the span asked for is honoured. */
    @Test
    public void r02_12_4_aFailedMasterPvLeavesTheSlavesLocalTrackingMeasurable() {
        LoopBindings lb = bindings(SLAVE, of(
                binding("pv", "PV", "PRIMARY", "TT-S", T0, null, null),
                binding("vp", "VP", "PRIMARY", "ZV-S", T0, null, null),
                binding("ppv@S", "PARTNER_PV", "DEPENDENCY", "TT-M", T0, null, MASTER)), HealthModes.ENFORCE, T0);
        long from = START + 3 * HOUR, to = START + 5 * HOUR;
        HealthTimeline t = HealthTimeline.of(list(lane(lb, 0, interval("TT-S", "OK", T0, null), T0),
                lane(lb, 1, interval("ZV-S", "OK", T0, null), T0),
                lane(lb, 2, interval("TT-M", "OK", T0, from), T0), lane(lb, 2, interval("TT-M", "F", from, to), from),
                lane(lb, 2, interval("TT-M", "OK", to, null), to)));
        PairHealthInput in = HealthEffects.pairInput(HealthFusion.choose(t, START, END).applied, SLAVE);
        HealthMask master = in.measurementMask(MASTER, START, END);
        assertTrue(master.known);
        assertEquals(1, master.excluded.size());
        assertEquals(from, master.excluded.get(0).fromMs);
        assertEquals(to, master.excluded.get(0).toMs);
        HealthMask slave = in.measurementMask(SLAVE, START, END);
        assertTrue("the slave's own PV is known and usable", slave.known && !slave.any());
        assertTrue(in.positionerMask(SLAVE, START, END).known);
        assertFalse(in.positionerMask(SLAVE, START, END).any());
        assertFalse("an unknown loop is not 'healthy'", in.measurementMask("OTHER", START, END).known);
        assertEquals(PairHealthInput.Validity.INVALID, in.measurement(MASTER, from, to));
        assertEquals(PairHealthInput.Validity.VALID, in.measurement(MASTER, to, END));
        assertEquals("a partly invalid span is not VALID", PairHealthInput.Validity.UNKNOWN, in.measurement(MASTER, START, END));
        assertEquals(PairHealthInput.Validity.VALID, in.measurement(SLAVE, START, END));
        // the Phase 2 default knows nothing
        assertFalse(PairHealthInput.NONE.measurementMask(MASTER, START, END).known);
    }

    /** D11 / D12 pending: simulation coverage is not verified; a PRM lane's freshness is change-only. Unlinked: unchanged. */
    @Test
    public void pendingPlantDataIsShownAsNotVerified() {
        HealthLanes h = HealthLanes.windowed(pvState(HealthModes.ENFORCE, "OK", START, START + 1), START, END);
        JsonNode n = lanesJson(h);
        assertEquals(HealthMask.SIMULATION_COVERAGE, n.path("simulation_coverage").asText());
        assertEquals(LoopHealthContext.FRESHNESS_CHANGE_ONLY, n.path("lanes").path("PV").path("freshness_basis").asText());
        assertFalse(n.path("pv_mask").path("excluded").size() > 0);
        assertNotEquals("", n.path("pv_mask").path("eligible_ms").asText());
        JsonNode none = lanesJson(HealthLanes.windowed(HealthTimeline.of(new HashMap<String, LoopHealthContextRecord>().values()), START, END));
        assertTrue(none.path("simulation_coverage").isMissingNode());
        assertTrue(none.path("pv_mask").isMissingNode());
    }
}
