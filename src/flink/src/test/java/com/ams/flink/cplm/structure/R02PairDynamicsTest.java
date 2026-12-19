package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.structure.CauseRules.Cause;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * SME review R02: H9 (CHG-397, T33) pair dynamics on eligible homogeneous segments with the excluded time by reason;
 * L2 (CHG-398, E01, T06) the link check applies the declared transforms; M2 (CHG-395, E02, T07) a lagged ramp that the
 * reference model explains is following; L3 (CHG-398) the positioner-lag tolerance helper.
 */
public class R02PairDynamicsTest {
    static final String M = PairEvaluatorTest.M, S = PairEvaluatorTest.S;
    static final long T0 = PairEvaluatorTest.T0;

    static CplmNormalizedSample at(String loop, long ts, String mode, double sp, double pv, double op, String quality) {
        CplmNormalizedSample s = PairEvaluatorTest.sample(loop, ts, mode, sp, pv, op, loop.equals(M) ? 600 : 20);
        s.quality = quality;
        return s;
    }

    @Test
    public void t33_onlyEligibleTimeFeedsTheDynamicsAndTheRestIsReportedByReason() {
        List<CplmNormalizedSample> master = new ArrayList<>(), slave = new ArrayList<>();
        for (int k = 0; k < 120; k++) {                                  // 10 min on a 5 s grid
            long ts = T0 + k * 5000L;
            boolean open = k >= 60 && k < 96;                            // 5-8 min: the slave in AUT
            boolean badPv = k >= 96;                                     // 8-10 min: closed, slave PV bad
            master.add(at(M, ts, open ? "IMAN" : "AUT", 100, 100, 50, "GOOD"));
            slave.add(at(S, ts, open ? "AUT" : "CAS", 100, 100, 40, badPv ? "BAD" : "GOOD"));
        }
        Map<String, List<CplmNormalizedSample>> peers = new HashMap<>();
        peers.put(M, master);
        PairAssessment a = PairEvaluator.evaluate(S, PairEvaluatorTest.structure(S, PairEvaluatorTest.SLAVE), slave, peers, T0,
                T0 + 600_000L, "4h", null, PairHealthInput.NONE);
        assertEquals("0-5 min closed and valid", 300.0, a.eligibleDurationS, 1e-9);
        assertEquals(1, a.eligibleSegments);
        assertEquals(300.0, a.dynamicsSegmentS, 1e-9);
        assertArrayEquals(new String[]{"STATE_OPEN", PairEligibility.SLAVE_INPUT_INVALID}, a.excludedReasons);
        assertArrayEquals(new double[]{180.0, 120.0}, a.excludedDurationsS, 1e-9);

        ObjectNode o = new ObjectMapper().createObjectNode();
        a.write(o);
        assertEquals(180.0, o.path("excluded_durations_s").path("STATE_OPEN").asDouble(), 1e-9);
        PairAssessment back = PairAssessment.read(o);
        assertEquals(300.0, back.eligibleDurationS, 1e-9);
        assertArrayEquals(a.excludedReasons, back.excludedReasons);
        assertArrayEquals(a.excludedDurationsS, back.excludedDurationsS, 1e-9);
    }

    @Test
    public void separatedPiecesAreNeverGluedAndAGapIsDataGap() {
        List<CplmNormalizedSample> master = new ArrayList<>(), slave = new ArrayList<>();
        int k = 0;
        for (long ts = T0; ts < T0 + 900_000L; ts += 5000L, k++) {
            if (ts >= T0 + 300_000L && ts < T0 + 360_000L) continue;     // a 60 s hole in both feeds
            boolean open = ts >= T0 + 600_000L && ts < T0 + 660_000L;
            master.add(at(M, ts, open ? "IMAN" : "AUT", 100, 100, 50, "GOOD"));
            slave.add(at(S, ts, open ? "AUT" : "CAS", 100, 100, 40, "GOOD"));
        }
        PairTimeline t = PairTimeline.of(slave, master, T0, T0 + 900_000L, 200);
        PairEligibility el = PairEligibility.of(t);
        assertEquals("split at the hole and at the open stretch", 3, el.segments.size());
        // 0-295 s: 59 steps of 5 s + the last instant held up to the 30 s gap limit; the later pieces are 240 s each
        assertEquals("the longest piece only, never the pieces added up", 325.0, el.longestS, 1e-9);
        assertEquals(805.0, el.eligibleS, 1e-9);
        assertEquals(35.0, el.excludedS.get(PairEligibility.DATA_GAP), 1e-9);     // a 65 s step: 30 s held, 35 s gap
        assertEquals(60.0, el.excludedS.get("STATE_OPEN"), 1e-9);
        assertFalse(el.whole(el.longest));
        assertEquals(t.ts[el.longest[0]], el.masterWithin(el.longest).get(0).eventTsMs);
    }

    @Test
    public void aFullyEligibleWindowReadsExactlyAsBefore() {
        List<List<CplmNormalizedSample>> p = PairEvaluatorTest.pair((i, n) -> new String[]{"CAS", "AUT"}, 0);
        PairTimeline t = PairTimeline.of(p.get(1), p.get(0), T0, PairEvaluatorTest.END, 200);
        PairEligibility el = PairEligibility.of(t);
        assertTrue(el.whole(el.longest));
        assertTrue(el.excludedS.isEmpty());
        assertTrue("the original list, not a copy", el.masterWithin(el.longest) == t.master);
    }

    // ---- L2 (E01) ----

    static PairMeasures.Scale scale(Double bias, Double rate) {
        PairMeasures.Scale sc = new PairMeasures.Scale();
        sc.slaveSpLow = 0;
        sc.slaveSpHigh = 200;                                            // 0-100 % master output -> 0-200 t/h
        sc.linkBias = bias;
        sc.linkRateLimit = rate;
        return sc;
    }

    @Test
    public void e01_theWorkingSetPointAppliesTheDeclaredRateLimit() {
        assertEquals("one second after 50 -> 55 %: 100 + 2 t/h", 102.0,
                PairMeasures.expectedWorkingSp(scale(null, 2.0), 200, 55, 100, 1.0), 1e-12);
        double naive = PairMeasures.expectedWorkingSp(scale(null, null), 200, 55, 100, 1.0);
        assertEquals(110.0, naive, 1e-12);
        assertEquals("a naive 4 % of span mismatch", 4.0, (naive - 102.0) / 200 * 100, 1e-12);
        assertEquals(105.0, PairMeasures.expectedWorkingSp(scale(5.0, null), 200, 50, Double.NaN, Double.NaN), 1e-12);
    }

    static PairTimeline linkTimeline(double bias, boolean rateLimited) {
        List<CplmNormalizedSample> master = new ArrayList<>(), slave = new ArrayList<>();
        double working = 100;
        for (int k = 0; k < 300; k++) {                                  // 1 s grid, the master steps 50 <-> 55 % every 10 s
            double op = (k / 10) % 2 == 0 ? 50 : 55;
            double target = op * 2.0 + bias;
            working = !rateLimited ? target : Math.max(working - 2, Math.min(working + 2, target));
            if (k == 0) working = target;
            master.add(at(M, T0 + k * 1000L, "AUT", 100, 100, op, "GOOD"));
            slave.add(at(S, T0 + k * 1000L, "CAS", working, working, 40, "GOOD"));
        }
        return PairTimeline.of(slave, master, T0, T0 + 300_000L, 200);
    }

    static PairAssessment link(PairTimeline t, PairMeasures.Scale sc) {
        List<Integer> closed = new ArrayList<>();
        for (int i = 0; i < t.size(); i++) closed.add(i);
        PairAssessment a = new PairAssessment();
        PairMeasures.link(a, t, sc, closed);
        return a;
    }

    @Test
    public void e01_t06_aLinkThatWorksAsConfiguredHasNoResidual() {
        PairTimeline t = linkTimeline(0, true);
        PairAssessment declared = link(t, scale(null, 2.0));
        assertEquals("OK", declared.linkState);
        assertEquals(0.0, declared.linkMismatchShare, 1e-12);
        PairAssessment naive = link(t, scale(null, null));
        assertEquals("not a scaling fault: unexplained", "UNEXPLAINED_DEMAND_MISMATCH", naive.linkState);

        PairTimeline biased = linkTimeline(5, false);
        assertEquals("OK", link(biased, scale(5.0, null)).linkState);
        assertEquals("UNEXPLAINED_DEMAND_MISMATCH", link(biased, scale(null, null)).linkState);
    }

    @Test
    public void theLinkTransformsAreReadFromTheCascadeSettings() {
        String json = PairEvaluatorTest.SLAVE.replace("\"partners\":", "\"settings\":{\"linkBias\":-2.5,\"linkRateLimit\":2},\"partners\":");
        CplmLoopStructure.Membership m = CplmLoopStructureParser.parse(S, json, null).memberships[0];
        assertEquals(-2.5, m.linkBias, 0);
        assertEquals(2.0, m.linkRateLimit, 0);
        String bad = PairEvaluatorTest.SLAVE.replace("\"partners\":", "\"settings\":{\"linkBias\":\"x\",\"linkRateLimit\":0},\"partners\":");
        CplmLoopStructure.Membership n = CplmLoopStructureParser.parse(S, bad, null).memberships[0];
        assertNull(n.linkBias);
        assertNull(n.linkRateLimit);
        assertNull(CplmLoopStructureParser.parse(S, PairEvaluatorTest.SLAVE, null).memberships[0].linkBias);
    }

    // ---- M2 (E02) ----

    /** E02: exp(-2s)/(3s+1) answering SP = t from rest at t = 0 (exact). */
    static double lagged(double t) {
        return t <= 2 ? 0 : (t - 2) - 3 * (1 - Math.exp(-(t - 2) / 3));
    }

    @Test
    public void e02_aHealthyLaggedRampIsExplainedByTheReferenceModel() {
        assertEquals("service error at 20 s", 4.99256, 20 - lagged(20), 1e-5);
        int n = 121;
        long[] ts = new long[n];
        double[] sp = new double[n];
        for (int k = 0; k < n; k++) {
            ts[k] = T0 + k * 1000L;
            sp[k] = k;
        }
        double[] pred = new ReferenceResponse(2, 3).predict(ts, sp, 0, n, 0);
        for (int k = 0; k < n; k++) assertEquals("residual at " + k + " s", 0.0, lagged(k) - pred[k], 1e-9);

        List<CplmNormalizedSample> master = new ArrayList<>(), slave = new ArrayList<>();
        for (int k = 0; k < n; k++) {
            master.add(at(M, ts[k], "AUT", 100, 100, 50, "GOOD"));
            slave.add(at(S, ts[k], "CAS", k, lagged(k), 40, "GOOD"));
        }
        PairTimeline t = PairTimeline.of(slave, master, T0, T0 + n * 1000L, 100);   // band 3 % of 100 = 3 < 5 lag error
        PairEligibility el = PairEligibility.of(t);
        List<Integer> all = new ArrayList<>();
        for (int i = 0; i < n; i++) all.add(i);
        PairMeasures.Scale sc = scale(null, null);
        PairAssessment service = new PairAssessment();
        PairMeasures.follow(service, t, sc, all, 1.0, new boolean[n], el);
        assertEquals("SERVICE_ERROR", service.followBasis);
        assertEquals("the plain SP - PV reads the lag as not following", "NOT_FOLLOWING", service.followState);

        sc.innerReference = new ReferenceResponse(2, 3);
        PairAssessment model = new PairAssessment();
        PairMeasures.follow(model, t, sc, all, 1.0, new boolean[n], el);
        assertEquals("MODEL_RESIDUAL", model.followBasis);
        assertEquals("FOLLOWS", model.followState);
        assertEquals(0.0, model.followModelResidualShare, 1e-12);
        assertEquals("the service error is kept", service.followOutsideShare, model.followOutsideShare, 1e-12);

        // without a model the lag is an observation only: no tuning or valve cause is supported
        PairAssessment a = R02CauseHypothesesTest.quiet();
        a.followState = service.followState;
        CauseRules.decide(a, PairHealthInput.NONE, 0, 1, () -> false);
        assertEquals(Cause.SLAVE_LIMITED_OR_NOT_FOLLOWING.name(), a.cause);
        assertTrue(a.unresolved);
        for (PairHypothesis h : a.hypotheses) assertFalse(h.cause, h.supported());
    }

    // ---- L3 ----

    @Test
    public void l3_aPositionerLagWithinTheToleranceIsNoMismatch() {
        int n = 60;
        long[] ts = new long[n];
        double[] cmd = new double[n], pos = new double[n], stuck = new double[n];
        for (int k = 0; k < n; k++) {
            ts[k] = T0 + k * 1000L;
            cmd[k] = 20 + k;                                             // a 1 %/s ramp
            pos[k] = 20 + Math.max(0, k - 5);                            // the positioner 5 s behind
            stuck[k] = 20;
        }
        // CHG-418: the one lag implementation is BranchMap.outsideWithLag (vp_lag_tolerance_s, default 3 s)
        assertFalse(BranchMap.outsideWithLag(ts, cmd, 40, pos[40], 1.0, 10_000));
        assertTrue("no lag allowed: 5 pp off", BranchMap.outsideWithLag(ts, cmd, 40, pos[40], 1.0, 0));
        assertTrue("a stuck valve is off whatever the lag", BranchMap.outsideWithLag(ts, cmd, 40, stuck[40], 1.0, BranchMap.lagMs()));
        double[] noCmd = new double[n];
        java.util.Arrays.fill(noCmd, Double.NaN);
        assertFalse("no command in reach, no claim", BranchMap.outsideWithLag(ts, noCmd, 40, pos[40], 1.0, 10_000));
        assertEquals(3000L, BranchMap.lagMs());
    }
}
