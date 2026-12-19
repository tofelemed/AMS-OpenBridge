package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmShortFeatureResult;
import com.ams.flink.cplm.FusionStep;
import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.health.HealthEffects;
import com.ams.flink.cplm.health.HealthInterval;
import com.ams.flink.cplm.health.HealthModes;
import com.ams.flink.cplm.health.HealthTimeline;
import com.ams.flink.cplm.health.LoopBindings;
import com.ams.flink.cplm.health.LoopHealthContextRecord;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.junit.Test;

import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static com.ams.flink.cplm.health.H2Fixtures.HOUR;
import static com.ams.flink.cplm.health.H2Fixtures.LOOP;
import static com.ams.flink.cplm.health.H2Fixtures.M;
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
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * Loop types H2 (CHG-302/303/304): the effects table on a verdict, fault 1 (a failed positioner counts), watch-only
 * (state visible and recorded, the verdict byte-identical to no health) and the HEALTH_EFFECT record.
 */
public class H2FusionEffectsTest {
    private static final long END = T0 + 36 * HOUR;
    private static final long START = END - 12 * HOUR;

    /** The stiction-shaped 12 h result of FusionStepTest (CONFIRMED stiction evidence, a VP that does not follow). */
    static CplmLongDiagnosticsResult stiction() {
        CplmShortFeatureResult s = new CplmShortFeatureResult();
        s.loopId = LOOP; s.loopType = "FIC"; s.windowKind = "12h"; s.windowStartMs = START; s.windowEndMs = END;
        s.sampleCount = 720; s.expectedSampleCount = 720; s.completeness = 1.0; s.autoPct = 0.99;
        s.gate0Status = "PASS"; s.gate1Status = "PASS"; s.gate2Status = "PASS"; s.gate2rStatus = "PASS";
        s.operatingRegionValid = true; s.gate3Status = "PASS"; s.gate4Status = "STRONG"; s.sufficientData = true;
        s.goodErrorPct = 0.8; s.effortRatio = 8; s.reversalCount = 10;
        CplmLongDiagnosticsResult l = new CplmLongDiagnosticsResult();
        l.loopId = LOOP; l.loopType = "FIC"; l.windowKind = "12h"; l.windowStartMs = START; l.windowEndMs = END;
        l.sampleCount = 1000; l.samplePeriodSec = 1; l.gate10Status = "PASS"; l.gate11Status = "PASS"; l.freezeIndexS = 0;
        l.acfRegularity = 1; l.fftPeakRatio = 1; l.triangularity = 1; l.horchOddness = 0.9; l.cornerScoreQualified = 0.8;
        l.phaseAreaNormPerCycle = 0.5; l.opRangePct = 12; l.effortRatio = 8; l.periodStatus = "VALID"; l.completedCycles = 20;
        l.gate5Status = "WARN"; l.gate6Status = "WARN"; l.gate7Status = "STRONG"; l.gate8Status = "STRONG";
        l.hasVp = true; l.vpEligibleSamples = 17_280; l.vpNonFollowingDwellS = 120;
        l.alignedShort = s;
        l.resolvedProfile = CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC);
        return l;
    }

    private static LoopBindings pvVp(String mode) {
        return HealthModes.ENFORCE.equals(mode)
                ? bindings(LOOP, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                        binding("vp", "VP", "PRIMARY", "ZV-1", T0, null, null)), HealthModes.ENFORCE, T0)
                : bindings(LOOP, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                        binding("vp", "VP", "PRIMARY", "ZV-1", T0, null, null)));
    }

    /** A timeline where the PV device is in {@code pv} and the positioner in {@code vp} for the whole window. */
    private static HealthTimeline states(String mode, String pv, String vp) {
        LoopBindings lb = pvVp(mode);
        return HealthTimeline.of(list(lane(lb, 0, interval("TT-1", pv, T0, null), T0), lane(lb, 1, interval("ZV-1", vp, T0, null), T0)));
    }

    private static CplmGateResult fuse(HealthLanes h) {
        return FusionStep.apply(stiction(), null, OpenConditions.none(), h, null).result();
    }

    private static String none() {
        return fuse(HealthLanes.none()).toJson();
    }

    private static List<String> effects(HealthTimeline t) {
        return HealthEffects.effects(HealthLanes.windowed(t, START, END));
    }

    @Test
    public void fault1_aFailedPositionerCounts() {
        // the old reading: a positioner INELIGIBLE record changes nothing in the verdict but its lane list
        LoopHealthContextRecord old = new LoopHealthContextRecord();
        old.loopId = LOOP; old.role = "VP"; old.deviceId = "ZV-1"; old.eligibility = "INELIGIBLE";
        old.descriptiveEligibility = "INELIGIBLE"; old.reason = "F_AFFECTS_SIGNAL"; old.hasInterval = true; old.fromMs = T0;
        CplmGateResult before = fuse(HealthLanes.of(Collections.singletonMap("VP", old)));
        CplmGateResult baseline = fuse(HealthLanes.none());
        assertEquals("the fault: the same family as with no health", baseline.selectedFamily, before.selectedFamily);
        assertTrue(before.familyDisqualifiers.stream().noneMatch(d -> d.contains("POSITIONER")));

        CplmGateResult after = fuse(HealthFusion.choose(states(HealthModes.ENFORCE, "OK", "F"), START, END).applied);
        assertTrue(after.familyDisqualifiers.contains("stiction:" + HealthVerdict.POSITIONER));
        assertTrue(after.familyDisqualifiers.contains("geometry:" + HealthVerdict.POSITIONER));
        assertNotEquals("STICTION", after.selectedFamily);
        assertEquals(HealthVerdict.NOT_EVALUATED, after.gate7Status);
        assertTrue(after.observabilityFlags.contains("HEALTH_POSITIONER_FAILED"));
        assertNotEquals(baseline.toJson(), after.toJson());
    }

    @Test
    public void effectsTable_perNe107State_onThePrimaryTransmitter() {
        assertEquals(Collections.singletonList(HealthEffects.WINDOW_EXCLUDED), effects(states(HealthModes.ENFORCE, "F", "OK")).subList(0, 1));
        assertTrue(effects(states(HealthModes.ENFORCE, "C", "OK")).contains(HealthEffects.FUNCTION_CHECK));
        assertTrue(effects(states(HealthModes.ENFORCE, "C", "OK")).contains(HealthEffects.LIMITED));
        // R02 12.2 / 12.3 (CHG-410, H4): a function check / simulation on the used PV excludes its time (E13)
        assertTrue(effects(states(HealthModes.ENFORCE, "C", "OK")).contains(HealthEffects.WINDOW_EXCLUDED));
        assertEquals(Collections.singletonList(HealthEffects.LIMITED), effects(states(HealthModes.ENFORCE, "S", "OK")));
        assertEquals(Collections.singletonList(HealthEffects.MAINTENANCE), effects(states(HealthModes.ENFORCE, "M", "OK")));
        assertEquals(Collections.emptyList(), effects(states(HealthModes.ENFORCE, "OK", "OK")));

        CplmGateResult f = fuse(HealthFusion.choose(states(HealthModes.ENFORCE, "F", "OK"), START, END).applied);
        assertTrue("PV failed: no verdict", f.diagnosis.startsWith("EXCLUDED_"));
        CplmGateResult m = fuse(HealthFusion.choose(states(HealthModes.ENFORCE, "M", "OK"), START, END).applied);
        CplmGateResult baseline = fuse(HealthLanes.none());
        assertEquals("M is a note: the diagnosis stands", baseline.diagnosis, m.diagnosis);
        assertEquals(baseline.selectedFamily, m.selectedFamily);
        assertTrue(m.observabilityFlags.contains("HEALTH_MAINTENANCE"));
    }

    @Test
    public void effectsTable_perSignalKind() {
        // a redundant transmitter failed: a caveat, never an exclusion (the primary still measures)
        LoopBindings lb = bindings(LOOP, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                binding("pv2", "PV", "REDUNDANT", "TT-2", T0, null, null)), HealthModes.ENFORCE, T0);
        HealthTimeline red = HealthTimeline.of(list(lane(lb, 0, interval("TT-1", "OK", T0, null), T0),
                lane(lb, 1, interval("TT-2", "F", T0, null), T0)));
        assertEquals(Collections.singletonList(HealthEffects.LIMITED), effects(red));
        // a compensation input in S: a caveat
        LoopBindings comp = bindings(LOOP, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                binding("pt", "PV", "COMPENSATION", "PT-1", T0, null, null)), HealthModes.ENFORCE, T0);
        HealthTimeline c = HealthTimeline.of(list(lane(comp, 0, interval("TT-1", "OK", T0, null), T0),
                lane(comp, 1, interval("PT-1", "S", T0, null), T0)));
        assertEquals(Collections.singletonList(HealthEffects.LIMITED), effects(c));
        // a positioner on OP beside the main device: counts as the positioner
        LoopBindings op = bindings(LOOP, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                binding("op", "OP", "VALVE_POSITIONER", "ZV-1", T0, null, null)), HealthModes.ENFORCE, T0);
        HealthTimeline o = HealthTimeline.of(list(lane(op, 0, interval("TT-1", "OK", T0, null), T0),
                lane(op, 1, interval("ZV-1", "F", T0, null), T0)));
        assertTrue(effects(o).contains(HealthEffects.POSITIONER_FAILED));
        // linked but never reported: NOT_CHECKED, a caveat only
        HealthTimeline silent = HealthTimeline.of(list(lane(pvVp(HealthModes.ENFORCE), 0, null, T0)));
        assertEquals(Collections.singletonList(HealthEffects.NOT_CHECKED), effects(silent));
        CplmGateResult nc = fuse(HealthFusion.choose(silent, START, END).applied);
        assertEquals(fuse(HealthLanes.none()).diagnosis, nc.diagnosis);
        assertTrue(nc.observabilityFlags.contains("HEALTH_NOT_CHECKED"));
    }

    /**
     * R02 12.3 (CHG-414, H10) replaced the window weighting for the USED PV: its one minute of F is not usable, and the
     * window's figures hold it, so this window gives no verdict (it was a "short fault" note before). Windows that do not
     * hold the minute keep their verdict (R02InstrumentHealthTest). A short F on another lane is still a short-fault note.
     */
    @Test
    public void windowWeighting_aOneMinuteFOnTheUsedPvExcludesThisWindow_aShortFaultElsewhereIsANote() {
        LoopBindings lb = pvVp(HealthModes.ENFORCE);
        HealthTimeline t = HealthTimeline.of(list(
                lane(lb, 0, interval("TT-1", "OK", T0, END - 60_000L), T0),
                lane(lb, 0, interval("TT-1", "F", END - 60_000L, null), END - 60_000L),
                lane(lb, 1, interval("ZV-1", "OK", T0, null), T0)));
        assertEquals(Collections.singletonList(HealthEffects.WINDOW_EXCLUDED), effects(t));
        CplmGateResult r = fuse(HealthFusion.choose(t, START, END).applied);
        assertEquals("EXCLUDED_INSTRUMENT_HEALTH", r.diagnosis);
        // a redundant transmitter's minute of F: a short-fault note, the verdict stands
        LoopBindings red = bindings(LOOP, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                binding("pv2", "PV", "REDUNDANT", "TT-2", T0, null, null)), HealthModes.ENFORCE, T0);
        HealthTimeline rt = HealthTimeline.of(list(lane(red, 0, interval("TT-1", "OK", T0, null), T0),
                lane(red, 1, interval("TT-2", "OK", T0, END - 60_000L), T0),
                lane(red, 1, interval("TT-2", "F", END - 60_000L, null), END - 60_000L)));
        assertEquals(Collections.singletonList(HealthEffects.SHORT_FAULT), effects(rt));
        CplmGateResult rr = fuse(HealthFusion.choose(rt, START, END).applied);
        assertFalse(rr.diagnosis.startsWith("EXCLUDED_"));
        assertTrue(rr.observabilityFlags.contains("HEALTH_SHORT_FAULT"));
    }

    /**
     * WATCH: the verdict is byte-identical to no health for every new-policy state. R02 12.3 (CHG-410): the exclusion of
     * an unusable (F) or simulated (C) used PV is not new policy and applies in WATCH too - only the PV lane is applied.
     */
    @Test
    public void watchOnly_theVerdictIsByteIdenticalToNoHealth_forEveryState() {
        String none = none();
        for (String pv : new String[]{"F", "C", "S", "M", "OK"}) {
            for (String vp : new String[]{"F", "OK"}) {
                HealthFusion.Choice c = HealthFusion.choose(states(HealthModes.WATCH, pv, vp), START, END);
                assertFalse(c.enforced);
                assertNotNull("the state is still read", c.watched);
                CplmGateResult r = fuse(c.applied);
                if ("F".equals(pv) || "C".equals(pv)) {
                    assertEquals(pv + "/" + vp, "EXCLUDED_INSTRUMENT_HEALTH", r.diagnosis);
                    assertTrue(c.applied.mandatory);
                    assertFalse("the positioner stays watch-only", r.familyDisqualifiers.contains("stiction:" + HealthVerdict.POSITIONER));
                } else {
                    assertEquals(pv + "/" + vp, none, r.toJson());
                }
            }
        }
        // ENFORCE on a loop with no linked lane in the window: also identical
        LoopBindings later = bindings(LOOP, of(binding("pv", "PV", "PRIMARY", "TT-1", END + HOUR, null, null)), HealthModes.ENFORCE, T0);
        HealthTimeline t = HealthTimeline.of(list(lane(later, 0, interval("TT-1", "F", END + HOUR, null), END + HOUR)));
        assertEquals(none, fuse(HealthFusion.choose(t, START, END).applied).toJson());
    }

    @Test
    public void healthEffectRecord_watchOnly_recordsWhatWouldChange_andPublishesNoChange() throws Exception {
        HealthTimeline t = states(HealthModes.WATCH, "OK", "F");
        HealthFusion.Step s = HealthFusion.apply(stiction(), null, new HashMap<>(), t, null, M, END + 5);
        assertEquals("published = no health", none(), s.outcome.result().toJson());
        assertNotNull(s.effectRecord);
        JsonNode n = M.readTree(s.effectRecord);
        assertEquals("HEALTH_EFFECT", n.path("record_kind").asText());
        assertEquals("effect:" + LOOP + ":12h", n.path("context_key").asText());
        assertEquals(HealthModes.WATCH, n.path("health_mode").asText());
        assertFalse(n.path("applied").asBoolean(true));
        assertTrue(n.path("changed").toString().contains("selected_family") || n.path("changed").toString().contains("G7"));
        assertTrue(n.path("effects").toString().contains(HealthEffects.POSITIONER_FAILED));

        // ENFORCE: the published verdict is the health one, the record says it was applied
        HealthFusion.Step e = HealthFusion.apply(stiction(), null, new HashMap<>(), states(HealthModes.ENFORCE, "OK", "F"), null, M, END + 5);
        assertNotEquals(none(), e.outcome.result().toJson());
        assertTrue(M.readTree(e.effectRecord).path("applied").asBoolean(false));

        // nothing would change: no record
        assertNull(HealthFusion.apply(stiction(), null, new HashMap<>(), states(HealthModes.WATCH, "OK", "OK"), null, M, END + 5).effectRecord);
        // a pre-H2 timeline never writes one
        Map<String, LoopHealthContextRecord> empty = new HashMap<>();
        assertNull(HealthFusion.apply(stiction(), null, new HashMap<>(), HealthTimeline.of(empty.values()), null, M, END + 5).effectRecord);
    }

    @Test
    public void aLastingEffectIsWrittenAboutTwiceADay_aNewOneAtOnce() {
        String sig = "false|[\"G7\"]|[\"POSITIONER_FAILED\"]|DETECTED|DETECTED";
        assertTrue(HealthEffectRecord.write(null, sig, END));
        String last = END + "|" + sig;
        assertFalse("15 min later, the same effect", HealthEffectRecord.write(last, sig, END + 15 * 60_000L));
        assertTrue("12 h later", HealthEffectRecord.write(last, sig, END + HealthEffectRecord.REPEAT_MS));
        assertTrue("a different effect", HealthEffectRecord.write(last, sig.replace("G7", "G8"), END + 15 * 60_000L));
        assertTrue("an older window (backfill order)", HealthEffectRecord.write(last, sig, END - 1));
    }

    @Test
    public void healthLanesJson_isUnchangedForAnUnlinkedOrPreH2Loop() {
        HealthInterval unused = interval("TT-1", "F", T0, null);
        assertNotNull(unused);
        assertEquals(HealthLanes.none().toJson(M).toString(),
                HealthLanes.windowed(HealthTimeline.of(Collections.emptyList()), START, END).toJson(M).toString());
    }
}
