package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.junit.Test;

import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.structure.Phase5Samples.*;
import static org.junit.Assert.*;

/** R02 section 9 (CHG-403, item M4): the installed ratio calculation and its three checks - T12-T15 (E03-E05). */
public class RatioR02Test {
    private static final int N = 200;

    private static CplmLoopStructure ratio(String settings) {
        return structure("R1", "RATIO", "RATIO_SLAVE", partner("W1", "WILD_FLOW"), settings);
    }

    private static TypeAssessment run(String settings, double wild, double sp, double pv) {
        List<CplmNormalizedSample> w = series(N, i -> sample("W1", i, wild, wild, 50, "AUT"));
        List<CplmNormalizedSample> s = series(N, i -> sample("R1", i, pv, sp, 40, "CAS"));
        return TypeEvaluator.evaluate("R1", ratio(settings), s, Collections.singletonMap("W1", w), START, end(N), null);
    }

    /** T12 / E03: wild 100, ratio 0.20, bias 5 -> expected SP 25, not 20; a slave at 25 has no route residual. */
    @Test
    public void t12TheBiasIsPartOfTheExpectedSp() {
        CplmLoopStructure.Membership m = ratio("{\"ratio\":0.2,\"ratioBias\":5,\"ratioBasis\":\"VOLUME\"}").memberships[0];
        assertEquals(25.0, RatioRules.expectedSp(m, 0.2, 100)[1], 1e-9);
        TypeAssessment a = run("{\"ratio\":0.2,\"ratioBias\":5,\"ratioBasis\":\"VOLUME\"}", 100, 25, 25);
        assertEquals(25.0, a.expectedSpMean, 1e-9);
        assertEquals(0.0, a.routeResidualMean, 1e-9);
        assertEquals("OK", a.ratioLinkState);
        assertEquals("OK", a.ratioErrorState);
        assertEquals("the achieved ratio is net of the bias", 0.2, a.achievedRatioMedian, 1e-9);
    }

    /** T13 / E04: a mass ratio 0.1 on volumetric meters (1000 / 800 kg/m3): wild 10 m3/h needs 1.25 m3/h, not 1. */
    @Test
    public void t13TheBasisConvertsTheWildFlow() {
        String s = "{\"ratio\":0.1,\"ratioBias\":0,\"ratioBasis\":\"MASS\",\"wildDensity\":1000,\"controlledDensity\":800}";
        assertEquals(1.25, RatioRules.expectedSp(ratio(s).memberships[0], 0.1, 10)[1], 1e-9);
        TypeAssessment a = run(s, 10, 1.25, 1.25);
        assertEquals(1.25, a.conversionFactor, 1e-12);
        assertEquals(0.0, a.routeResidualMean, 1e-9);
        assertEquals("OK", a.ratioErrorState);
        TypeAssessment naive = run(s, 10, 1.0, 1.0);                       // the naive 1 m3/h: 20 % short
        assertEquals("HIGH", naive.ratioErrorState);
        assertEquals("CHECK_RATIO_LINK", naive.ratioLinkState);
    }

    /** T14 / E05: raw demand 50, working SP = PV = 40: route residual -10 with no limit; 0 with an active limit of 40. */
    @Test
    public void t14RouteResidualTrackingErrorAndAchievedRatioAreSeparate() {
        TypeAssessment free = run("{\"ratio\":0.5,\"ratioBias\":0,\"ratioBasis\":\"VOLUME\"}", 100, 40, 40);
        assertEquals(-10.0, free.routeResidualMean, 1e-9);
        assertEquals(0.0, free.trackingErrorMean, 1e-9);
        assertEquals(0.4, free.achievedRatioMedian, 1e-9);
        assertEquals("CHECK_RATIO_LINK", free.ratioLinkState);
        assertEquals("FOLLOWS", free.followState);
        TypeAssessment limited = run("{\"ratio\":0.5,\"ratioBias\":0,\"ratioBasis\":\"VOLUME\",\"ratioSpHigh\":40}", 100, 40, 40);
        assertEquals(0.0, limited.routeResidualMean, 1e-9);
        assertEquals(0.0, limited.trackingErrorMean, 1e-9);
        assertEquals("the shortfall against the unconstrained demand remains", -10.0, limited.limitShortfallMean, 1e-9);
        assertEquals(1.0, limited.limitActiveShare, 1e-12);
        assertEquals("OK", limited.ratioLinkState);
        assertNotEquals("an intended limit is not a ratio error", "HIGH", limited.ratioErrorState);
        assertTrue(limited.flags.contains("RATIO_LIMIT_ACTIVE"));
    }

    /** T15: wild flow near zero or reversed: the ratio is not evaluable (never a ratio error, never OK); tracking stays. */
    @Test
    public void t15NearZeroOrReverseWildFlowIsNotEvaluable() {
        String s = "{\"ratio\":0.5,\"ratioBias\":0,\"ratioBasis\":\"VOLUME\",\"ratioLowWildFlow\":1}";
        TypeAssessment low = run(s, 0.02, 0.01, 0.01);
        assertEquals(RatioRules.LOW_WILD_FLOW, low.ratioErrorState);
        assertEquals(RatioRules.LOW_WILD_FLOW, low.ratioLinkState);
        assertEquals("FOLLOWS", low.followState);
        assertNull(low.ratioErrorMedianPct);
        TypeAssessment rev = run(s, -5, 0.01, 0.01);
        assertEquals(RatioRules.REVERSE_FLOW, rev.ratioErrorState);
        assertTrue(rev.flags.contains("RATIO_REVERSE_WILD_FLOW"));
        TypeAssessment allowed = run(s.replace("}", ",\"reverseFlow\":\"ALLOW\"}"), -5, -2.5, -2.5);
        assertEquals("ALLOW evaluates a negative wild flow", "OK", allowed.ratioErrorState);
    }

    /** D07 pending: without a declared basis and bias no ratio claim and no basis figures; the tracking error stays. */
    @Test
    public void withoutTheDeclaredBasisNoRatioClaim() {
        TypeAssessment a = run("{\"ratio\":0.5}", 100, 40, 40);
        assertEquals(RatioRules.NOT_DECLARED, a.basisState);
        assertEquals(RatioRules.NOT_DECLARED, a.ratioErrorState);
        assertEquals(RatioRules.NOT_DECLARED, a.ratioLinkState);
        assertNull(a.routeResidualMean);
        assertNull(a.achievedRatioMedian);
        assertEquals(0.0, a.trackingErrorMean, 1e-9);
        assertTrue(a.flags.contains("RATIO_BASIS_NOT_DECLARED"));
        assertFalse(a.flags.contains("RATIO_CHECK_LINK"));
    }
}
