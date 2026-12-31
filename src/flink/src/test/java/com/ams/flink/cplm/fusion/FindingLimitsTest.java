package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.CplmGateFusionEngine;
import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmShortFeatureResult;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * CHG-457: what an oscillation and an effort finding must rest on before it may be "suspected" or "confirmed": full periods
 * and a moving valve; the valve movement measured on the PV range; and a valve that is not at its limit.
 */
public class FindingLimitsTest {
    private static final CplmLoopDynamicsProfile FIC = CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC);

    private CplmShortFeatureResult s = shortSlice();
    private CplmLongDiagnosticsResult l = longSlice();
    private CplmLoopDynamicsProfile profile = FIC.copy();

    private static CplmShortFeatureResult shortSlice() {
        CplmShortFeatureResult s = new CplmShortFeatureResult();
        s.loopId = "L1"; s.loopType = "FIC"; s.windowKind = "12h"; s.windowEndMs = 12 * 3_600_000L;
        s.sampleCount = 8640; s.expectedSampleCount = 8640; s.completeness = 1.0; s.autoPct = 1.0;
        s.gate0Status = "PASS"; s.gate1Status = "PASS"; s.gate2Status = "PASS"; s.gate2rStatus = "PASS";
        s.operatingRegionValid = true; s.gate3Status = "PASS"; s.gate4Status = "PASS"; s.sufficientData = true;
        return s;
    }

    private static CplmLongDiagnosticsResult longSlice() {
        CplmLongDiagnosticsResult l = new CplmLongDiagnosticsResult();
        l.loopId = "L1"; l.loopType = "FIC"; l.windowKind = "12h"; l.windowEndMs = 12 * 3_600_000L;
        l.sampleCount = 8640; l.samplePeriodSec = 5; l.periodStatus = "NO_VALID_CYCLE"; l.opRangePct = 10;
        l.gate5Status = "PASS"; l.gate6Status = "PASS"; l.gate7Status = "PASS"; l.gate8Status = "PASS";
        l.gate9Status = "PASS"; l.gate10Status = "PASS"; l.gate11Status = "PASS";
        return l;
    }

    private CplmGateResult fuse() {
        return CplmGateFusionEngine.fuse(s, l, false, false, profile);
    }

    private void oscillating(int halfPeriods) {
        l.gate5Status = "WARN";
        l.acfRegularity = 1.0;
        l.acfPeriodS = 600;
        l.acfPeriodCandidateCount = halfPeriods;
    }

    /** The effort inputs as the short tier computes them from sigma OP (%), sigma PV (EU) and the declared PV span (EU). */
    private void effort(double opStd, double pvStd, double span) {
        s.opStd = opStd;
        s.pvStd = pvStd;
        s.effortRatio = opStd / pvStd;
        s.activityRatioNorm = (opStd / 100) / (pvStd / span);
        s.gate4Status = s.activityRatioNorm > 8 ? "STRONG" : s.activityRatioNorm > 3 ? "WARN" : "PASS";
    }

    // --- oscillation: full periods -------------------------------------------------------------------------------

    @Test
    public void threeFullPeriodsMayBeConfirmed() {
        oscillating(6);
        CplmGateResult r = fuse();
        assertEquals("CONFIRMED_OSCILLATION", r.diagnosis);
        assertFalse(r.observabilityFlags.contains("FEW_PERIODS"));
    }

    @Test
    public void twoFullPeriodsAreSuspectedAtMost() {
        for (int halfPeriods = 4; halfPeriods <= 5; halfPeriods++) {
            l = longSlice();
            oscillating(halfPeriods);
            CplmGateResult r = fuse();
            assertEquals("SUSPECTED_OSCILLATION", r.diagnosis);
            assertEquals(0.89, r.confidence, 1e-9);
            assertTrue(r.observabilityFlags.contains("FEW_PERIODS"));
        }
    }

    @Test
    public void fewerPeriodsAreDetectedAtMost_alsoFromTheSpectrum() {
        for (int halfPeriods = 0; halfPeriods <= 3; halfPeriods++) {
            l = longSlice();
            oscillating(halfPeriods);
            l.fftPeakRatio = 0.95;
            l.gate6Status = "WARN";
            CplmGateResult r = fuse();
            assertEquals(halfPeriods + " half periods", "DETECTED_OSCILLATION", r.diagnosis);
            assertEquals(0.54, r.confidence, 1e-9);
            assertTrue(r.observabilityFlags.contains("FEW_PERIODS"));
        }
    }

    @Test
    public void aWeakOscillationKeepsItsOwnScoreAndNoFlag() {
        oscillating(2);
        l.acfRegularity = 0.45;
        CplmGateResult r = fuse();
        assertEquals("DETECTED_OSCILLATION", r.diagnosis);
        assertEquals(0.45, r.confidence, 1e-9);
        assertFalse("the score was not limited", r.observabilityFlags.contains("FEW_PERIODS"));
    }

    // --- oscillation: the valve must move ------------------------------------------------------------------------

    @Test
    public void anOscillationWithoutValveMovementIsDetectedAtMost() {
        oscillating(20);
        profile.opTravelFloorPct = 2.0;                       // G9.min_command_range_pp of the loop's type
        l.opRangePct = 1.1;
        CplmGateResult r = fuse();
        assertEquals("DETECTED_OSCILLATION", r.diagnosis);
        assertEquals(0.54, r.confidence, 1e-9);
        assertTrue(r.observabilityFlags.contains("VALVE_NOT_MOVING"));

        l.opRangePct = 2.0;
        assertEquals("the loop type's own minimum is enough", "CONFIRMED_OSCILLATION", fuse().diagnosis);
        profile.opTravelFloorPct = 1.0;
        l.opRangePct = 1.1;
        assertEquals("a slower type asks for less", "CONFIRMED_OSCILLATION", fuse().diagnosis);
    }

    // --- a sticking valve: also needs a moving valve that is not at its limit ---------------------------------------

    /** Review of CHG-457: held back as an oscillation, the same swing must not come out as a stronger valve finding. */
    @Test
    public void aStickingValveNeedsAMovingValveToo() {
        oscillating(20);
        l.triangularity = 0.95;
        l.gate7Status = "STRONG";
        s.reversalCount = 40;
        profile.opTravelFloorPct = 2.0;
        l.opRangePct = 10;
        assertTrue("the fixture has the valve evidence", fuse().stictionFamilyScore > 0.6);
        l.opRangePct = 1.1;
        CplmGateResult r = fuse();
        assertTrue(r.diagnosis, r.diagnosis.startsWith("DETECTED_"));
        assertTrue("stiction " + r.stictionFamilyScore, r.stictionFamilyScore <= 0.54);

        l.opRangePct = 10;
        l.acfPeriodCandidateCount = 3;
        assertTrue("its shape is measured on every cycle: the period count does not limit it", fuse().stictionFamilyScore > 0.6);

        l.acfPeriodCandidateCount = 20;
        s.saturationPct = 0.6;
        r = fuse();
        assertEquals("NONE", r.selectedFamily);
        assertTrue(r.familyDisqualifiers.contains("stiction:AT_LIMIT"));
    }

    // --- effort: on the PV range ---------------------------------------------------------------------------------

    @Test
    public void effortIsScoredOnThePvRange() {
        effort(8.1, 1, 35);                                   // raw 8.1 said "confirmed"; on the range it is 2.8
        assertEquals("NONE", fuse().selectedFamily);
        effort(2, 1, 300);                                    // 6 times the PV movement is the 75 % of the card
        CplmGateResult r = fuse();
        assertEquals("SUSPECTED_EXCESSIVE_EFFORT", r.diagnosis);
        assertEquals(0.75, r.effortScore, 1e-9);
        effort(2, 1, 425);
        assertEquals("CONFIRMED_EXCESSIVE_EFFORT", fuse().diagnosis);
    }

    @Test
    public void effortWithoutAPvRangeIsDetectedAtMost() {
        s.effortRatio = 12;
        s.activityRatioNorm = null;
        s.gate4Status = "STRONG";
        CplmGateResult r = fuse();
        assertEquals("DETECTED_EXCESSIVE_EFFORT", r.diagnosis);
        assertEquals(0.54, r.confidence, 1e-9);
        assertTrue(r.observabilityFlags.contains("EFFORT_NOT_SCALED"));
        assertFalse(r.observabilityFlags.contains("PV_RANGE_SUSPECT"));
    }

    @Test
    public void aRangeThePvCannotHaveIsNotUsed() {
        effort(9, 1, 1.9);                                    // sigma can never exceed half of the range it moves in
        CplmGateResult r = fuse();
        assertEquals("DETECTED_EXCESSIVE_EFFORT", r.diagnosis);
        assertTrue(r.observabilityFlags.contains("PV_RANGE_SUSPECT"));
        assertTrue(r.observabilityFlags.contains("EFFORT_NOT_SCALED"));
        effort(9, 1, 2.1);
        r = fuse();
        assertEquals("NONE", r.selectedFamily);
        assertFalse(r.observabilityFlags.contains("PV_RANGE_SUSPECT"));
    }

    // --- a valve at its limit ------------------------------------------------------------------------------------

    @Test
    public void aValveAtItsLimitHasNoOscillationOrEffortFinding() {
        oscillating(20);
        effort(9, 1, 100);
        s.saturationPct = 0.51;
        l.gate10Status = "WARN";                              // a long dwell at the limit qualifies effort on its own
        CplmGateResult r = fuse();
        assertEquals("INSUFFICIENT_EVIDENCE", r.diagnosis);
        assertEquals("NONE", r.selectedFamily);
        assertTrue(r.observabilityFlags.contains("AT_LIMIT"));
        assertTrue(r.familyDisqualifiers.contains("oscillation:AT_LIMIT"));
        assertTrue(r.familyDisqualifiers.contains("effort:AT_LIMIT"));
        assertTrue(r.insufficientEvidenceReason, r.insufficientEvidenceReason.contains("valve at its limit"));
        assertFalse(r.oscillationQualified);

        s.saturationPct = 0.5;
        r = fuse();
        assertEquals("CONFIRMED_OSCILLATION", r.diagnosis);
        assertFalse(r.observabilityFlags.contains("AT_LIMIT"));
    }

    @Test
    public void atItsLimitTheVerdictAlwaysSaysSo_soAnOpenEventIsNotTakenAsRecovered() {
        s.saturationPct = 0.9;                                // nothing swings: also not a proof that the oscillation is gone
        CplmGateResult r = fuse();
        assertEquals("INSUFFICIENT_EVIDENCE", r.diagnosis);
        assertTrue(r.observabilityFlags.contains("AT_LIMIT"));
        assertTrue(r.familyDisqualifiers.contains("oscillation:AT_LIMIT"));
        assertTrue(r.familyDisqualifiers.contains("effort:AT_LIMIT"));
    }
}
