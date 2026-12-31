package com.ams.flink.cplm;

import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.fusion.EligibilityStatus;
import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.structure.NormalModeDetail;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.junit.Test;

import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * SME review R02 workstream D through the Fusion job's own step (FusionStep): persistence over disjoint windows (CHG-421,
 * T39), the eligibility vocabulary and absent-not-zero metrics (CHG-423, R02 17), the normal-mode duty note (CHG-420, T34)
 * and a master's slave-demand movement (CHG-426, T46).
 */
public class R02WorkstreamDFusionTest {
    private static final ObjectMapper M = new ObjectMapper();
    private static final long H = 3_600_000L;

    private static CplmLongDiagnosticsResult window(long end) {
        CplmLongDiagnosticsResult l = CascadeFusionTest.stiction();
        l.windowStartMs = end - 12 * H;
        l.windowEndMs = end;
        l.alignedShort.windowStartMs = end - 12 * H;
        l.alignedShort.windowEndMs = end;
        return l;
    }

    private static FusionStep.Outcome step(CplmLongDiagnosticsResult l, List<String> prior) {
        return FusionStep.apply(l, prior, OpenConditions.none(), HealthLanes.none(), CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC));
    }

    @Test
    public void t39_overlappingWindowsNeverSatisfyPersistence_disjointOnesDo() {
        long end = 1_000 * H;
        FusionStep.Outcome a = step(window(end), null);
        assertFalse(a.result().persistenceSatisfied);
        // the next three 15-minute marks re-use 11 h 45 min of the same data: still one vote
        List<String> h = a.nextFamilies();
        for (int k = 1; k <= 3; k++) {
            FusionStep.Outcome o = step(window(end + k * 15 * 60_000L), h);
            assertFalse("overlapping mark " + k, o.result().persistenceSatisfied);
            assertTrue(o.result().observabilityFlags.contains("PERSISTENCE_CAP"));
            assertEquals(1, o.result().persistenceAgreeCount);
            h = o.nextFamilies();
        }
        // the window that starts where the first one ended is disjoint from it: two independent agreeing intervals
        FusionStep.Outcome disjoint = step(window(end + 12 * H), h);
        assertTrue(disjoint.result().persistenceSatisfied);
        assertEquals(2, disjoint.result().persistenceAgreeCount);
    }

    /** CHG-457: windows with missing data or with the loop in manual are neither a yes nor a no (Marun, 31 Dec: 27 findings held). */
    @Test
    public void windowsThatCouldNotBeJudgedAreSkipped_notCountedAgainst() {
        long end = 1_000 * H;
        List<String> h = step(window(end), null).nextFamilies();
        for (int k = 1; k <= 4; k++) {                                       // two days of windows without enough data / in manual
            CplmLongDiagnosticsResult l = window(end + k * 12 * H);
            if (k % 2 == 0) l.alignedShort.gate0Status = "FAIL"; else l.alignedShort.gate1Status = "EXCLUDED";
            h = step(l, h).nextFamilies();
        }
        CplmLongDiagnosticsResult noShort = window(end + 54 * H);
        noShort.alignedShort = null;                                          // INSUFFICIENT_DATA
        h = step(noShort, h).nextFamilies();
        FusionStep.Outcome again = step(window(end + 66 * H), h);
        assertEquals(2, again.result().persistenceAgreeCount);
        assertTrue(again.result().persistenceSatisfied);

        // a complete window that found nothing is still a "no"
        h = step(window(end), null).nextFamilies();
        for (int k = 1; k <= 2; k++) {
            CplmLongDiagnosticsResult l = window(end + k * 12 * H);
            quiet(l);
            FusionStep.Outcome o = step(l, h);
            assertEquals("NONE", o.result().selectedFamily);
            h = o.nextFamilies();
        }
        assertFalse(step(window(end + 36 * H), h).result().persistenceSatisfied);
    }

    private static void quiet(CplmLongDiagnosticsResult l) {
        l.acfRegularity = 0; l.fftPeakRatio = 0; l.triangularity = 0; l.horchOddness = 0; l.cornerScoreQualified = 0;
        l.effortRatio = 0; l.alignedShort.effortRatio = 0; l.alignedShort.activityRatioNorm = null; l.alignedShort.gate4Status = "PASS";
        l.gate5Status = "PASS"; l.gate6Status = "PASS"; l.gate7Status = "PASS"; l.gate8Status = "PASS"; l.gate9Status = "PASS";
        l.gate10Status = "PASS";
    }

    @Test
    public void l6_aDuplicateDeliveryOrRefireIsNotASecondVote() {
        long end = 1_000 * H;
        FusionStep.Outcome first = step(window(end), null);
        FusionStep.Outcome dup = step(window(end), first.nextFamilies());
        assertEquals("one vote for one window, however often it arrives", 1, dup.result().persistenceAgreeCount);
        assertEquals("one history entry per window", first.nextFamilies(), dup.nextFamilies());
        assertEquals("a stable verdict for the same input", first.result().toJson(), dup.result().toJson());
    }

    @Test
    public void m9_eligibilityAndAbsentNotZero() throws Exception {
        CplmLongDiagnosticsResult l = window(1_000 * H);
        l.gate9Status = "PENDING";                       // G9 never ran: its metrics are absent, never 0
        l.phaseAreaNormPerCycle = 0;
        l.validatedPeriodS = 0;
        CplmGateResult r = step(l, null).result();
        JsonNode j = M.readTree(r.toJson());
        assertTrue(j.get("phase_area_norm_per_cycle").isNull());
        assertTrue(j.get("corner_score").isNull());
        assertTrue("a 0 s period is not a measurement", j.get("validated_period_s").isNull());
        assertTrue("an evaluated gate keeps its value", j.get("triangularity").isNumber());
        JsonNode e = j.get("eligibility");
        assertEquals("INSUFFICIENT_DATA", e.path("G9").path("status").asText());
        assertFalse("an evaluated gate is absent from the object", e.has("G7"));
        assertEquals("the gate statuses themselves are unchanged", "NOT_EVALUATED", j.path("gates").path("G9").asText());
        Map<String, String[]> m = EligibilityStatus.of(r);
        for (String[] v : m.values()) assertFalse(EligibilityStatus.EVALUATED.equals(v[0]));
    }

    @Test
    public void m9_theVocabulary() {
        CplmGateResult r = new CplmGateResult();
        r.gate0Status = "FAIL";
        r.gate0Reason = "BAD_QUALITY";
        assertEquals(EligibilityStatus.INVALID_INPUT, EligibilityStatus.of(r).get("G3")[0]);
        r.gate0Reason = "INCOMPLETE";
        assertEquals(EligibilityStatus.INSUFFICIENT_DATA, EligibilityStatus.of(r).get("G3")[0]);
        r.gate0Status = "PASS";
        r.diagnosis = "EXCLUDED_INSTRUMENT_HEALTH";
        assertEquals(EligibilityStatus.INVALID_INPUT, EligibilityStatus.of(r).get("G5")[0]);
        r.diagnosis = "EXCLUDED_MODE";
        assertEquals(EligibilityStatus.NOT_APPLICABLE, EligibilityStatus.of(r).get("G5")[0]);
        r.diagnosis = "EXCLUDED_NOT_SELECTED";
        r.structure = new com.ams.flink.cplm.structure.TypeAssessment();
        r.structure.signalState = "MISSING";
        assertEquals(EligibilityStatus.UNKNOWN_CONTEXT, EligibilityStatus.of(r).get("G5")[0]);
        r.diagnosis = "NO_CALL";
        assertEquals("missing member signals alone keep the gate's own reason",
                EligibilityStatus.INSUFFICIENT_DATA, EligibilityStatus.of(r).get("G5")[0]);
        r.structure = null;
        r.longMetricsQualified = true;
        r.observabilityFlags.add("NO_STEP_TEST");
        assertEquals(EligibilityStatus.INSUFFICIENT_EXCITATION, EligibilityStatus.of(r).get("G12")[0]);
        r.methodEligibility.put("G5", new com.ams.flink.cplm.engine.MethodEligibility.Verdict("LIMITED", "BANDWIDTH", ""));
        assertEquals("BANDWIDTH", EligibilityStatus.of(r).get("G5")[1]);
        r.gate5Status = "NOT_APPLICABLE";
        assertEquals(EligibilityStatus.NOT_APPLICABLE, EligibilityStatus.of(r).get("G5")[0]);
        r.gate5Status = "WARN";
        assertNull("evaluated", EligibilityStatus.of(r).get("G5"));
    }

    @Test
    public void t34_theNormalModeNoteNeedsADeclaredDuty() {
        CplmLongDiagnosticsResult l = window(1_000 * H);
        l.alignedShort.normalMode = "CAS";
        l.alignedShort.normalModePct = 0.4;
        l.alignedShort.normalModeDetail = new NormalModeDetail();
        l.alignedShort.normalModeDetail.knownPct = 0.4;
        CplmGateResult noDuty = step(l, null).result();
        assertFalse("D10 pending: no compliance note", noDuty.observabilityFlags.contains("NOT_IN_NORMAL_MODE"));
        assertTrue(noDuty.toJson().contains("\"normal_mode_detail\":{"));
        l.alignedShort.normalModeDetail.requiredDuty = NormalModeDetail.DUTY_ALWAYS;
        l.alignedShort.normalModeDetail.requiredPct = 0.4;
        assertTrue(step(l, null).result().observabilityFlags.contains("NOT_IN_NORMAL_MODE"));
        l.alignedShort.normalModeDetail.requiredPct = 1.0;
        assertFalse("100 % when required", step(l, null).result().observabilityFlags.contains("NOT_IN_NORMAL_MODE"));
    }

    @Test
    public void t46_aMastersTravelIsSlaveDemandMovement_keptSeparateFromG4() throws Exception {
        CplmLongDiagnosticsResult m = window(1_000 * H);
        m.cascade = CascadeFusionTest.cascade("MASTER");
        JsonNode j = M.readTree(step(m, null).result().toJson());
        assertEquals("SLAVE_DEMAND_MOVEMENT", j.path("op_travel_meaning").asText());
        assertTrue("travel_per_day stays its own metric", j.has("travel_per_day"));
        assertTrue("G4 activity stays its own gate", j.path("gates").has("G4"));
        assertFalse("a standalone loop's JSON has no such key", step(window(1_000 * H), null).result().toJson().contains("op_travel_meaning"));
    }
}
