package com.ams.flink.cplm;

import com.ams.flink.cplm.structure.PairAssessment;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-265 / CHG-266 / CHG-267 / CHG-270: the fusion stage's role rules on a real fuse - the stiction-shaped window of
 * FusionStepTest, fused as a standalone loop, as a cascade master, as a cascade slave with and without a quiet SP, and
 * as a loop its cascade state excludes; and one problem per pair through FusionStep.
 */
public class CascadeFusionTest {
    private static final String L1 = "L1";
    private static final long HOUR = 3_600_000L;
    private static final long END = Instant.parse("2026-11-20T12:00:00Z").toEpochMilli();

    private static CplmLoopDynamicsProfile fic() {
        return CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC);
    }

    /** FusionStepTest.stiction: a window the engine confirms as stiction when standalone. */
    static CplmLongDiagnosticsResult stiction() {
        CplmShortFeatureResult s = new CplmShortFeatureResult();
        s.loopId = L1; s.loopType = "FIC"; s.windowKind = "12h"; s.windowEndMs = END;
        s.sampleCount = 720; s.expectedSampleCount = 720; s.completeness = 1.0; s.autoPct = 0.99;
        s.gate0Status = "PASS"; s.gate1Status = "PASS"; s.gate2Status = "PASS"; s.gate2rStatus = "PASS";
        s.operatingRegionValid = true; s.gate3Status = "PASS"; s.gate4Status = "STRONG"; s.sufficientData = true;
        s.goodErrorPct = 0.8; s.effortRatio = 8; s.reversalCount = 10;
        CplmLongDiagnosticsResult l = new CplmLongDiagnosticsResult();
        l.loopId = L1; l.loopType = "FIC"; l.windowKind = "12h"; l.windowStartMs = END - 12 * HOUR; l.windowEndMs = END;
        l.sampleCount = 1000; l.samplePeriodSec = 1; l.gate10Status = "PASS"; l.gate11Status = "PASS"; l.freezeIndexS = 0;
        l.acfRegularity = 1; l.fftPeakRatio = 1; l.triangularity = 1; l.horchOddness = 0.9; l.cornerScoreQualified = 0.8;
        l.phaseAreaNormPerCycle = 0.5; l.opRangePct = 12; l.effortRatio = 8; l.periodStatus = "VALID"; l.completedCycles = 20;
        l.gate5Status = "WARN"; l.gate6Status = "WARN"; l.gate7Status = "STRONG"; l.gate8Status = "STRONG";
        l.hasVp = true; l.vpEligibleSamples = 17_280; l.vpNonFollowingDwellS = 120;
        l.alignedShort = s;
        l.resolvedProfile = fic();
        return l;
    }

    static PairAssessment cascade(String role) {
        PairAssessment p = new PairAssessment();
        p.structureId = "7f1c";
        p.role = role;
        p.masterLoopId = "MASTER".equals(role) ? L1 : "M1";
        p.slaveLoopId = "MASTER".equals(role) ? "S1" : L1;
        p.partnerLoopId = "MASTER".equals(role) ? "S1" : "M1";
        p.closedShare = 1.0;
        p.spQuietShare = 1.0;
        p.ownJudgedShare = 1.0;
        p.linkState = "OK";
        return p;
    }

    /** A final-element (valve) finding: stiction or geometry selected at a band. */
    static boolean valve(CplmGateResult r) {
        return ("stiction".equals(r.selectedFamily) || "geometry".equals(r.selectedFamily)) && r.diagnosis.matches("^(DETECTED|CLASSIFIED|SUSPECTED|CONFIRMED)_.*");
    }

    static CplmGateResult fuse(CplmLongDiagnosticsResult l) {
        return FusionStep.apply(l, new ArrayList<>(), null, null, fic()).result();
    }

    @Test
    public void aStandaloneWindowIsFusedExactlyAsBefore() {
        CplmGateResult a = fuse(stiction());
        assertNull(a.cascade);
        assertNull(a.normalMode);
        String json = a.toJson();
        assertFalse(json.contains("\"cascade\""));
        assertFalse(json.contains("\"normal_mode\""));
        assertTrue("the standalone verdict is a valve finding: " + a.diagnosis, valve(a));
        assertEquals("deterministic", json, fuse(stiction()).toJson());
    }

    @Test
    public void aMasterHasNoValveAndNoEffortCheck() {
        CplmLongDiagnosticsResult l = stiction();
        l.cascade = cascade("MASTER");
        CplmGateResult r = fuse(l);
        assertEquals("NOT_APPLICABLE", r.gate7Status);
        assertEquals("NOT_APPLICABLE", r.gate8Status);
        assertEquals("NOT_APPLICABLE", r.gate9Status);
        assertEquals("NOT_APPLICABLE", r.gate14Status);
        assertEquals("NOT_APPLICABLE", r.gate4Status);
        assertFalse("never a valve finding on a master: " + r.diagnosis, valve(r));
        assertTrue(r.familyDisqualifiers.contains("stiction:NOT_APPLICABLE_FOR_ROLE"));
        assertTrue(r.toJson().contains("\"cascade\""));
        CplmGateResult alone = fuse(stiction());
        assertEquals("the run ids do not move", alone.methodRunIds, r.methodRunIds);
        assertEquals(alone.bundleHash, r.bundleHash);
        assertEquals(alone.datasetHash, r.datasetHash);
    }

    @Test
    public void aSlavesValveIsJudgedOnlyWhileItsSetPointIsQuiet() {
        CplmLongDiagnosticsResult quiet = stiction();
        quiet.cascade = cascade("SLAVE");
        CplmGateResult q = fuse(quiet);
        assertEquals("quiet SP: the valve check as for any loop", fuse(stiction()).diagnosis, q.diagnosis);
        assertEquals("NOT_APPLICABLE", q.gate2Status);
        assertEquals("a slave keeps G14 (it has a valve)", fuse(stiction()).gate14Status, q.gate14Status);

        // a record written before CHG-274 (no valve mask share): the old rule, SP quiet only
        CplmLongDiagnosticsResult moving = stiction();
        moving.cascade = cascade("SLAVE");
        moving.cascade.spQuietShare = 0.5;
        CplmGateResult m = fuse(moving);
        assertFalse(valve(m));
        assertTrue(m.familyDisqualifiers.contains("stiction:ROLE_MASK_SP_NOT_QUIET"));
        assertEquals("NOT_APPLICABLE", m.gate7Status);
    }

    /** CHG-274: in a closed cascade the slave's SP moves with the master; its valve shape is judged while it controls. */
    @Test
    public void aClosedCascadeSlavesValveIsJudgedWhileItControls() {
        CplmLongDiagnosticsResult closed = stiction();
        closed.cascade = cascade("SLAVE");
        closed.cascade.spQuietShare = 0.007;                       // the lab: SP quiet 0.7 % of a closed window
        closed.cascade.slaveValveMaskShare = 1.0;                  // closed the whole window
        CplmGateResult c = fuse(closed);
        assertTrue("closed: the valve check runs: " + c.diagnosis, valve(c));
        assertFalse(c.familyDisqualifiers.contains("stiction:ROLE_MASK_NOT_CLOSED_OR_SP_QUIET"));
        assertEquals("effort keeps the SP-quiet mask", "NOT_APPLICABLE", c.gate4Status);

        CplmLongDiagnosticsResult open = stiction();
        open.cascade = cascade("SLAVE");
        open.cascade.spQuietShare = 0.5;
        open.cascade.slaveValveMaskShare = 0.6;                    // neither closed nor quiet for 40 % of the window
        CplmGateResult o = fuse(open);
        assertFalse(valve(o));
        assertTrue(o.familyDisqualifiers.contains("stiction:ROLE_MASK_NOT_CLOSED_OR_SP_QUIET"));
        assertEquals("NOT_APPLICABLE", o.gate7Status);
    }

    @Test
    public void theCascadeStateExcludesBeforeTheModeGate() {
        CplmLongDiagnosticsResult l = stiction();
        l.cascade = cascade("MASTER");
        l.cascade.closedShare = 0.1;
        l.cascade.openShare = 0.9;
        l.cascade.ownJudgedShare = 0.1;
        l.cascade.ownExclusion = "WAITING_FOR_SLAVE";
        assertFalse("CHG-420 (R02 D10): no declared duty, no 'should be closed' note",
                fuse(l).observabilityFlags.contains("CASCADE_NOT_CLOSED"));
        l.alignedShort.normalMode = "AUT";
        l.alignedShort.normalModeDetail = new com.ams.flink.cplm.structure.NormalModeDetail();
        l.alignedShort.normalModeDetail.requiredDuty = "ALWAYS";
        CplmGateResult r = fuse(l);
        assertEquals("EXCLUDED_WAITING_FOR_SLAVE", r.diagnosis);
        assertTrue(r.observabilityFlags.contains("CASCADE_NOT_CLOSED"));
        assertTrue(r.recommendation.contains("S1"));

        CplmLongDiagnosticsResult b = stiction();
        b.cascade = cascade("SLAVE");
        b.cascade.ownExclusion = "BYPASSED";
        assertEquals("EXCLUDED_BYPASSED", fuse(b).diagnosis);
    }

    @Test
    public void aMasterWhoseSlaveIsInPrimaryDirectIsJudgedAlone() {
        CplmLongDiagnosticsResult l = stiction();
        l.cascade = cascade("MASTER");
        l.cascade.closedShare = 0;
        l.cascade.primaryDirectShare = 1.0;
        CplmGateResult r = fuse(l);
        assertEquals(fuse(stiction()).diagnosis, r.diagnosis);
        assertEquals(fuse(stiction()).gate7Status, r.gate7Status);
    }

    @Test
    public void theMastersErrorIsReJudgedOnItsClosedPeriods() {
        CplmLongDiagnosticsResult l = stiction();
        l.cascade = cascade("MASTER");
        l.cascade.closedShare = 0.8;
        l.cascade.ownMaskedSamples = 500;
        l.cascade.ownMaskedGoodErrorPct = 0.1;
        assertEquals("WARN", fuse(l).gate3Status);
        l.cascade.ownMaskedGoodErrorPct = 0.99;
        assertEquals("PASS", fuse(l).gate3Status);
        l.cascade.closedShare = 0.6;
        assertEquals("too little closed time", "NOT_APPLICABLE", fuse(l).gate3Status);
        l.cascade.closedShare = 1.0;
        l.cascade.ownMaskedGoodErrorPct = 0.1;
        assertEquals("closed throughout: as today", fuse(stiction()).gate3Status, fuse(l).gate3Status);
    }

    @Test
    public void aDeclaredNormalModeIsPublishedAndFlaggedWhenNotKept() {
        CplmLongDiagnosticsResult l = stiction();
        l.alignedShort.normalMode = "CAS";
        l.alignedShort.normalModePct = 0.4;
        // CHG-420 (R02 D10): the note is a duty verdict - it needs the declared duty and judges closed-when-required
        l.alignedShort.normalModeDetail = new com.ams.flink.cplm.structure.NormalModeDetail();
        l.alignedShort.normalModeDetail.requiredDuty = "ALWAYS";
        l.alignedShort.normalModeDetail.requiredPct = 0.4;
        CplmGateResult r = fuse(l);
        assertEquals("CAS", r.normalMode);
        assertTrue(r.observabilityFlags.contains("NOT_IN_NORMAL_MODE"));
        assertTrue(r.toJson().contains("\"normal_mode\":\"CAS\""));
        assertEquals("a note, never a block", fuse(stiction()).diagnosis, r.diagnosis);
        l.alignedShort.normalModeDetail.requiredPct = 0.99;
        assertFalse(fuse(l).observabilityFlags.contains("NOT_IN_NORMAL_MODE"));
    }

    @Test
    public void thePairProblemIsCountedOnceThroughFusionStep() {
        CplmLongDiagnosticsResult l = stiction();
        l.cascade = cascade("SLAVE");
        l.cascade.problemExists = true;
        l.cascade.cause = "TOO_CLOSE_IN_SPEED";
        l.cascade.causeLoopId = "M1";
        l.cascade.countedOnLoopId = "M1";
        l.cascade.affectedLoopId = L1;
        l.cascade.causeReason = "speed ratio 2.0";
        CplmGateResult r = fuse(l);
        assertEquals("EXCLUDED_COUNTED_ON_PARTNER", r.diagnosis);
        assertEquals(fuse(stiction()).diagnosis, r.cascade.ownDiagnosis);
        assertTrue(r.toJson().contains("\"own_diagnosis\""));
    }
}
