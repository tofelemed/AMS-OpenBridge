package com.ams.flink.cplm;

import com.ams.flink.cplm.structure.TypeAssessment;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;

import static org.junit.Assert.*;

/**
 * CHG-360..CHG-364 (loop types Phase 5): the fusion rules on a real fuse - the stiction-shaped window of FusionStepTest
 * (CascadeFusionTest.stiction), fused with a ratio, split range, override and feedforward assessment.
 */
public class Phase5FusionTest {

    private static TypeAssessment t(String kind, String role) {
        TypeAssessment a = new TypeAssessment();
        a.kind = kind;
        a.role = role;
        a.structureId = "p5";
        a.signalState = "OK";
        a.signalShare = 1.0;
        a.ownJudgedShare = 1.0;
        return a;
    }

    private static CplmGateResult fuse(TypeAssessment a) {
        CplmLongDiagnosticsResult l = CascadeFusionTest.stiction();
        l.alignedShort.gate4WarnRatio = 2.0;
        l.alignedShort.gate4HighRatio = 4.0;
        l.structure = a;
        return FusionStep.apply(l, new ArrayList<>(), null, null, CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC)).result();
    }

    @Test
    public void missingMemberSignalsAddOnlyTheStructureObject() {
        CplmGateResult base = CascadeFusionTest.fuse(CascadeFusionTest.stiction());
        TypeAssessment a = t("RATIO", "RATIO_SLAVE");
        a.signalState = "MISSING";
        a.signalShare = 0.0;
        CplmLongDiagnosticsResult l = CascadeFusionTest.stiction();
        l.structure = a;
        CplmGateResult r = CascadeFusionTest.fuse(l);
        String json = r.toJson();
        assertTrue(json.contains("\"structure\":{"));
        assertEquals(base.toJson(), json.replaceAll(",\"structure\":\\{[^}]*\\}", ""));
    }

    @Test
    public void aRatioSlaveHasNoSetPointCheckAndValveChecksWaitForAQuietSetPoint() {
        TypeAssessment a = t("RATIO", "RATIO_SLAVE");
        a.spQuietShare = 0.5;
        CplmGateResult r = fuse(a);
        assertEquals("NOT_APPLICABLE", r.gate2Status);
        assertEquals("NOT_APPLICABLE", r.gate7Status);
        assertFalse("no valve finding while the SP moves with the wild flow", CascadeFusionTest.valve(r));
        assertTrue(r.familyDisqualifiers.contains("stiction:ROLE_MASK_SP_NOT_QUIET"));
    }

    @Test
    public void anOverrideCandidateNotSelectedIsNeverAFault() {
        TypeAssessment a = t("OVERRIDE", "CANDIDATE");
        a.ownExclusion = "NOT_SELECTED";
        a.notSelectedShare = 0.9;
        a.reason = "SELECTED:PIC2";
        CplmGateResult r = fuse(a);
        assertEquals("EXCLUDED_NOT_SELECTED", r.diagnosis);
        assertTrue(r.recommendation, r.recommendation.contains("PIC2"));
        assertFalse(CascadeFusionTest.valve(r));
    }

    @Test
    public void theFeedforwardPartIsNotExcessiveEffort() {
        CplmGateResult base = fuse(null);
        assertEquals("STRONG", base.gate4Status);
        TypeAssessment a = t("FEEDFORWARD", "SLAVE");
        a.ffExplainedShare = 0.9;
        a.feedbackEffortFactor = 0.1;                        // 8 x 0.1 = 0.8 < warn 2.0
        a.ffQuietShare = 1.0;
        CplmGateResult r = fuse(a);
        assertEquals("PASS", r.gate4Status);
        assertTrue(r.familyDisqualifiers.contains("effort:FEEDFORWARD_PART"));
        a.ffQuietShare = 0.3;                                 // and the valve shape only while the feedforward is quiet
        r = fuse(a);
        assertFalse(CascadeFusionTest.valve(r));
        assertEquals("NOT_APPLICABLE", r.gate8Status);
    }

    @Test
    public void splitRangeValveShapeBelongsToOneSide() {
        TypeAssessment both = t("SPLIT_RANGE", "MASTER");
        CplmGateResult r = fuse(both);
        assertFalse("the window crosses the split: no whole-output valve finding", CascadeFusionTest.valve(r));
        assertTrue(r.familyDisqualifiers.contains("stiction:SPLIT_RANGE_BOTH_SIDES"));
        TypeAssessment b = t("SPLIT_RANGE", "MASTER");
        b.dominantSide = "B";
        b.finding = "FINAL_ELEMENT_NONLINEARITY";
        b.findingValve = "B";
        b.valves = new ArrayList<>();
        TypeAssessment.Valve v = new TypeAssessment.Valve();
        v.valve = "B";
        v.state = "STUCK";
        b.valves.add(v);
        r = fuse(b);
        assertTrue("one side held the window: the valve finding stays: " + r.diagnosis, CascadeFusionTest.valve(r));
        assertTrue(r.recommendation, r.recommendation.contains("valve B is stuck"));
        assertTrue(r.observabilityFlags.containsAll(Arrays.asList("VALVE_SHAPE_ON_VALVE_B", "SPLIT_VALVE_FINDING")));
    }

    @Test
    public void aClearSplitRangeWindowGetsTheValveFinding() {
        TypeAssessment b = t("SPLIT_RANGE", "MASTER");
        b.finding = "FINAL_ELEMENT_NONLINEARITY";
        b.findingValve = "A";
        CplmGateResult r = new CplmGateResult();
        r.loopId = "L1";
        r.diagnosis = "NO_CALL";
        r.structure = b;
        com.ams.flink.cplm.structure.TypeAttribution.apply(r);
        assertEquals("DETECTED_FINAL_ELEMENT_NONLINEARITY", r.diagnosis);
        assertEquals("LOW", r.severity);
        assertTrue(r.recommendation.contains("valve A"));
        r.diagnosis = "EXCLUDED_MODE";
        r.recommendation = "x";
        com.ams.flink.cplm.structure.TypeAttribution.apply(r);
        assertEquals("an excluded window is left as it is", "EXCLUDED_MODE", r.diagnosis);
    }
}
