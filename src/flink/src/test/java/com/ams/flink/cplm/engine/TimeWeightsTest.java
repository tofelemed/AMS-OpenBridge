package com.ams.flink.cplm.engine;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.CplmShortFeatureResult;
import org.junit.Test;

import java.util.ArrayList;
import java.util.List;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-424 (SME review R02 15.3, E16, acceptance test T35; item M12): irregular updates are weighted by hold duration; a
 * periodic contract (the historian's regular grid) gives exactly the sample-count numbers it gave before.
 */
public class TimeWeightsTest {

    private static CplmLoopDynamicsProfile profile(String acquisition) {
        CplmLoopDynamicsProfile p = CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC);
        p.acquisitionMode = acquisition;
        return p;
    }

    private static CplmNormalizedSample sample(long tsMs, double pv, double sp, int gridS) {
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = "L1"; s.loopType = "FIC"; s.eventTsMs = tsMs; s.pv = pv; s.sp = sp; s.op = 40; s.mode = "AUTO"; s.quality = "GOOD";
        s.gridSeconds = gridS;
        return s;
    }

    @Test
    public void t35_e16_timeMeanIs25NotTheSampleMean20() {
        List<CplmNormalizedSample> s = new ArrayList<>();
        s.add(sample(0, 10, 0, 0));
        s.add(sample(1_000, 20, 0, 0));
        s.add(sample(4_000, 30, 0, 0));
        double[] w = TimeWeights.of(s, 10_000, profile("RBE"));
        assertArrayEquals("holds until the next value or the validity end t = 10 s", new double[]{1, 3, 6}, w, 1e-12);
        double[] v = {10, 20, 30};
        assertEquals("time mean (10x1 + 20x3 + 30x6) / 10", 25.0, TimeWeights.mean(v, w), 1e-12);
        assertEquals("the event-count mean it replaces", 20.0, SignalMath.mean(v), 1e-12);
        assertEquals("time-weighted absolute error", 25.0, TimeWeights.meanAbs(new double[]{-10, 20, -30}, w), 1e-12);
        assertEquals(10.0, TimeWeights.observedSeconds(w), 1e-12);
    }

    @Test
    public void theFirstHoldStartsAtTheFirstValue_unobservedTimeStaysOutOfTheDenominator() {
        List<CplmNormalizedSample> s = new ArrayList<>();
        s.add(sample(4_000, 10, 0, 0));
        s.add(sample(6_000, 20, 0, 0));
        double[] w = TimeWeights.of(s, 10_000, profile("SAMPLE_HOLD"));
        assertArrayEquals(new double[]{2, 4}, w, 1e-12);
        assertEquals("4 s before the first value are unobserved, not filled", 6.0, TimeWeights.observedSeconds(w), 1e-12);
    }

    @Test
    public void aPeriodicContractKeepsEqualWeights() {
        List<CplmNormalizedSample> s = new ArrayList<>();
        s.add(sample(0, 10, 0, 5));
        s.add(sample(9_000, 20, 0, 5));
        assertNull(TimeWeights.of(s, 10_000, profile("PERIODIC")));
        assertNull(TimeWeights.of(s, 10_000, null));
        assertFalse(TimeWeights.irregular(profile("PERIODIC")));
        assertTrue(TimeWeights.irregular(profile("rbe")));
    }

    /** 12 samples on a declared 10 s grid: eleven with zero error in the first 11 s, then one error of 10 held 109 s. */
    private static List<CplmNormalizedSample> burstThenHold() {
        List<CplmNormalizedSample> s = new ArrayList<>();
        for (int i = 0; i < 11; i++) s.add(sample(i * 1_000L, 50, 50, 10));
        s.add(sample(11_000L, 40, 50, 10));
        return s;
    }

    @Test
    public void theShortWindowIsHoldWeightedOnlyForAnIrregularContract() {
        CplmShortFeatureResult rbe = ShortFeatureCalculator.computeShortFeatures(burstThenHold(), 0, 120_000, "1m", profile("RBE"));
        CplmShortFeatureResult periodic = ShortFeatureCalculator.computeShortFeatures(burstThenHold(), 0, 120_000, "1m", profile("PERIODIC"));
        assertTrue(rbe.sufficientData && periodic.sufficientData);
        assertEquals("periodic: the sample mean, as before", 10.0 / 12.0, periodic.mae, 1e-12);
        assertEquals("irregular: the 109 s hold weighs", 10.0 * 109.0 / 120.0, rbe.mae, 1e-12);
        assertEquals(11.0 / 12.0, periodic.goodErrorPct, 1e-12);
        assertEquals(11.0 / 120.0, rbe.goodErrorPct, 1e-12);
        assertEquals("TIME", rbe.statBasis);
        assertEquals(120.0, rbe.observedTimeS, 1e-12);
        assertNull("parity: a periodic window carries no basis", periodic.statBasis);
        assertFalse(periodic.toJson().contains("stat_basis"));
        assertTrue(rbe.toJson().contains("\"stat_basis\":\"TIME\""));
        assertEquals("round trip", "TIME", CplmShortFeatureResult.fromJson(rbe.toJson()).statBasis);
    }
}
