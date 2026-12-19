package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateFusionEngine;
import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.structure.CauseRules.Cause;
import org.junit.Test;

import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;

/**
 * SME review R02 H6 (CHG-393, E18, R02 pages 11-12): a healthy PI loop with a fixed set point answering a sinusoidal
 * disturbance draws an elliptical OP-PV loop (normalised area 0.5554) - a shape that looks like a valve loop. Shape alone
 * must never confirm stiction nor name the pair cause SLAVE_VALVE.
 */
public class R02HealthyPiShapeTest {
    static final double W = 2 * Math.PI / 120;                         // 120 s disturbance period
    static final long GRID_MS = 2000;
    static final long T0 = PairEvaluatorTest.T0, END = T0 + 4 * 3_600_000L;

    /** E18: u = 2 sin wt (output deviation), y = -0.05 (sin wt + cos wt) (PV deviation), SP = 50 fixed. */
    static List<CplmNormalizedSample> healthyPi(String loop, String mode) {
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (long ts = T0; ts < END; ts += GRID_MS) {
            double t = (ts - T0) / 1000.0, u = 2 * Math.sin(W * t), y = -0.05 * (Math.sin(W * t) + Math.cos(W * t));
            CplmNormalizedSample s = PairEvaluatorTest.sample(loop, ts, mode, 50, 50 + y, 50 + u, 20);
            s.gridSeconds = (int) (GRID_MS / 1000);
            s.vp = 50 + u;                                              // the valve follows its output exactly
            out.add(s);
        }
        return out;
    }

    @Test
    public void e18_theEllipseHasTheNormalisedArea05554() {
        List<CplmNormalizedSample> s = healthyPi(PairEvaluatorTest.S, "AUT");
        int n = (int) (120_000 / GRID_MS);                              // one period
        double area = 0, xmin = Double.MAX_VALUE, xmax = -Double.MAX_VALUE, ymin = Double.MAX_VALUE, ymax = -Double.MAX_VALUE;
        for (int k = 0; k < n; k++) {
            CplmNormalizedSample a = s.get(k), b = s.get((k + 1) % n);
            area += a.op * b.pv - b.op * a.pv;
            xmin = Math.min(xmin, a.op);
            xmax = Math.max(xmax, a.op);
            ymin = Math.min(ymin, a.pv);
            ymax = Math.max(ymax, a.pv);
        }
        area = Math.abs(area) / 2;
        // analytic: pi * 0.1 / (4 * 0.1 * sqrt 2) = pi / (4 sqrt 2) = 0.5554
        assertEquals(Math.PI / (4 * Math.sqrt(2)), 0.5554, 1e-4);
        assertEquals(0.5554, area / ((xmax - xmin) * (ymax - ymin)), 0.01);
    }

    @Test
    public void e18_standaloneFusionNeverConfirmsStiction() {
        List<CplmNormalizedSample> s = healthyPi(PairEvaluatorTest.S, "AUT");
        CplmLoopDynamicsProfile fic = CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC);
        CplmGateResult r = CplmGateFusionEngine.fuseFromSamples(s, T0, END, "4h", false, false, fic);
        // the loop does oscillate (a real 120 s disturbance): an oscillation finding is right; stiction is not
        assertFalse("diagnosis " + r.diagnosis, "CONFIRMED_STICTION".equals(r.diagnosis));
        assertFalse("no qualified stiction from a healthy ellipse", r.stictionQualified && "stiction".equals(r.selectedFamily)
                && "CONFIRMED".equals(r.gate15Status));
    }

    @Test
    public void e18_thePairNeverNamesTheSlaveValveFromTheShape() {
        List<CplmNormalizedSample> slave = healthyPi(PairEvaluatorTest.S, "CAS"), master = new ArrayList<>();
        for (CplmNormalizedSample x : slave) {
            master.add(PairEvaluatorTest.sample(PairEvaluatorTest.M, x.eventTsMs, "AUT", 100, 100, 25, 600));   // 25 % -> SP 50
        }
        Map<String, List<CplmNormalizedSample>> peers = new HashMap<>();
        peers.put(PairEvaluatorTest.M, master);
        PairAssessment a = PairEvaluator.evaluate(PairEvaluatorTest.S, PairEvaluatorTest.structure(PairEvaluatorTest.S,
                PairEvaluatorTest.SLAVE), slave, peers, T0, END, "4h", null, PairHealthInput.NONE);
        assertNotEquals(Cause.SLAVE_VALVE.name(), a.cause);
        assertNotEquals("STICTION_QUALIFIED", a.slaveShapeState);

        // force the shape check itself (the cause rules run it only when the pair has a problem)
        PairTimeline t = PairTimeline.of(slave, master, T0, END, 200);
        PairMeasures.slaveShape(a, t, CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC), T0, END, "4h");
        assertNotEquals("STICTION_QUALIFIED", a.slaveShapeState);
        PairAssessment d = R02CauseHypothesesTest.quiet();
        d.slavePeriodS = 120;
        d.slaveShapeState = a.slaveShapeState;
        CauseRules.decide(d, PairHealthInput.NONE, 0, 1, () -> !"NO_SHAPE".equals(d.slaveShapeState)
                && !"NOT_EVALUATED".equals(d.slaveShapeState));
        assertNotEquals(Cause.SLAVE_VALVE.name(), d.cause);
    }
}
