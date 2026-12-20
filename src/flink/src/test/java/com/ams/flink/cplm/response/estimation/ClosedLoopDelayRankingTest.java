package com.ams.flink.cplm.response.estimation;

import com.ams.flink.cplm.response.metrics.EventDataset;
import com.ams.flink.cplm.response.model.ModelFamily;
import com.ams.flink.cplm.response.model.ProcessModel;
import org.junit.Test;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-445 (lab run 6, 20 Dec, cascade LTA_TIC10101 / LTA_FIC10102, scenario cascade-sp-steps): the closed-loop PEM ranked its
 * delays on objectives summed over fewer samples the longer the delay, so a delay near the event's end won (master servo step:
 * gain -31, dead time 316 s on a 235 s event; slave routine window: dead time 582.5 s on a 600 s window). The fixtures are two
 * of the lab's own events (samples from traverse.cpa.loop.samples.v1, the capture's 120 s pre-support included); the plant
 * (scripts/sim/looptypes/lt_plant.py): master temperature K -0.6 degC per % of the slave's span, tau 90 s, dead time 10 s,
 * behind the slave's flow loop; slave valve-to-flow K 1.9 m3/h per %, tau 3 s, dead time 1 s, read every 5 s.
 */
public class ClosedLoopDelayRankingTest {

    /** A lab event as ResponseCapture.close builds it (epoch seconds), resampled as ResponseEvaluator does for a uniform-grid fit. */
    static final class LabEvent {
        final EventDataset fit;
        final double u0;

        LabEvent(EventDataset fit, double u0) {
            this.fit = fit;
            this.u0 = u0;
        }
    }

    static LabEvent lab(String resource) throws Exception {
        List<double[]> rows = new ArrayList<>();
        double t0, tEnd;
        try (BufferedReader r = new BufferedReader(new InputStreamReader(
                ClosedLoopDelayRankingTest.class.getResourceAsStream("/cplm/response/" + resource), StandardCharsets.UTF_8))) {
            String[] head = r.readLine().split(",");
            t0 = Double.parseDouble(head[0]);
            tEnd = Double.parseDouble(head[1]);
            for (String line = r.readLine(); line != null; line = r.readLine()) {
                if (line.trim().isEmpty()) continue;
                String[] p = line.split(",");
                rows.add(new double[] {Double.parseDouble(p[0]), Double.parseDouble(p[1]), Double.parseDouble(p[2]), Double.parseDouble(p[3])});
            }
        }
        int n = rows.size();
        double[] t = new double[n], y = new double[n], sp = new double[n], u = new double[n];
        boolean[] v = new boolean[n];
        double u0 = Double.NaN;
        for (int i = 0; i < n; i++) {
            double[] row = rows.get(i);
            t[i] = row[0];
            y[i] = row[1];
            sp[i] = row[2];
            u[i] = row[3];
            v[i] = true;
            if (t[i] < t0) u0 = u[i];
        }
        EventDataset d = new EventDataset(t, y, sp, u, v, t0, tEnd);
        assertFalse("the lab's reads are not on an exact grid", d.isUniform(1e-6));
        return new LabEvent(d.resampledUniform(d.medianDt() / 2), u0);
    }

    static EstimationResult pem(LabEvent e) {
        EstimatorSettings s = new EstimatorSettings();                          // the job's defaults: dead time up to 600 s
        return new ClosedLoopPemEstimator().estimate(e.fit, e.u0, ModelFamily.FOPDT, s);
    }

    /** Lab (before): gain -31.4, dead time 316.5 s, tau 461 s. The plant's outer path: about -0.6, 10 s + the slave, 90 s + the slave. */
    @Test
    public void theMastersLabServoStepGivesThePlantsOuterModel() throws Exception {
        EstimationResult r = pem(lab("run6-master-servo-step.csv"));
        EstimationResult.Candidate best = r.best();
        assertNotNull(r.state + " " + r.reason, best);
        ProcessModel m = best.model;
        String what = m.toString();
        assertFalse("not at a bound: " + what, best.boundsHit);
        assertTrue("gain near the plant's -0.6: " + what, m.gain < -0.3 && m.gain > -1.0);
        assertTrue("small dead time: " + what, m.theta >= 0 && m.theta <= 40);
        assertTrue("time constant near the plant's 90 s: " + what, m.tau >= 50 && m.tau <= 200);
    }

    /**
     * Lab (before): dead time 582.5 s on the 600 s window, tau 35 s, gain -0.40. The best fit puts most of the valve-to-flow
     * response inside one grid step (a 3 s lag read every 5 s) and its pole is the flow disturbance's; the next first-order fit
     * explains the window clearly worse: no model, never a confident wrong one.
     */
    @Test
    public void theSlavesLabRoutineWindowIsNotIdentified() throws Exception {
        EstimationResult r = pem(lab("run6-slave-routine-window.csv"));
        assertEquals(r.reason, EstimationResult.State.NOT_ESTIMATED, r.state);
        assertEquals(ClosedLoopPemEstimator.FASTER_THAN_SAMPLES, r.reason);
        assertTrue(r.candidates.isEmpty());
    }

    /** A delay wide of the plant's (600 s, 120 grid steps) still finds the 10 s dead time: the long delays no longer win by default. */
    @Test
    public void aWideDelaySearchFindsTheDeadTime() {
        EstimatorSettings s = new EstimatorSettings();
        s.thetaMaxS = 600;
        EstimationResult r = new ClosedLoopPemEstimator().estimate(ClosedLoopPemEstimatorTest.closedLoop(10.0, 0.2, 2, 160), 50, ModelFamily.FOPDT, s);
        assertNotNull(r.state + " " + r.reason, r.best());
        ProcessModel m = r.best().model;
        assertFalse(m.toString(), r.best().boundsHit);
        assertEquals(m.toString(), 10.0, m.theta, 5.0);
        assertEquals(m.toString(), 2.0, m.gain, 0.3);
        assertEquals(m.toString(), 30.0, m.tau, 8.0);
    }

    /** The plant's 10 s dead time is the search's last delay (5 s, the fraction of a step on top): at its bound (CHG-440: no model). */
    @Test
    public void aBestDelayOnTheSearchsLastDelayIsAtItsBound() {
        EstimatorSettings s = new EstimatorSettings();
        s.thetaMaxS = 5;
        EstimationResult r = new ClosedLoopPemEstimator().estimate(ClosedLoopPemEstimatorTest.closedLoop(10.0, 0.2, 2, 400), 50, ModelFamily.FOPDT, s);
        assertNotNull(r.state + " " + r.reason, r.best());
        assertTrue(r.best().model.toString(), r.best().boundsHit);
        s.thetaMaxS = 30;
        EstimationResult wide = new ClosedLoopPemEstimator().estimate(ClosedLoopPemEstimatorTest.closedLoop(10.0, 0.2, 2, 400), 50, ModelFamily.FOPDT, s);
        assertFalse("inside the search: not at a bound", wide.best().boundsHit);
    }

    @Test
    public void theBoundRule() {
        EstimatorSettings s = new EstimatorSettings();
        assertTrue("last delay searched", DelaySearch.atBound(120, 120, 30, s));
        assertFalse("inside the search", DelaySearch.atBound(119, 120, 30, s));
        assertFalse("no delay could be searched beyond 0", DelaySearch.atBound(0, 0, 30, s));
        assertTrue("time constant at the declared maximum", DelaySearch.atBound(3, 120, s.tauMaxS * 0.995, s));
        assertFalse("no time constant (underdamped / IPDT)", DelaySearch.atBound(3, 120, Double.NaN, s));
        assertEquals("before the record: the first sample", 4.0, DelaySearch.input(new double[] {4, 5, 6}, -3), 0);
        assertEquals(6.0, DelaySearch.input(new double[] {4, 5, 6}, 2), 0);
    }

    /** A ZOH first-order lag with a fractional delay is in the form; a zero cancelling the pole or an inverse first step is not. */
    @Test
    public void theFirstOrderForm() {
        double a = 0.9, k = 2;
        for (double f : new double[] {0, 0.4, 1}) {
            double b1 = k * (1 - Math.pow(a, 1 - f)), b2 = k * (Math.pow(a, 1 - f) - a);
            assertNull("ZOH FOPDT, f " + f, ClosedLoopPemEstimator.firstOrderForm(a, b1, b2));
        }
        assertNull("split noise inside the tolerance (lab master: b1 / b = 2.4, a = 0.98)", ClosedLoopPemEstimator.firstOrderForm(0.9812, 2.37, -1.37));
        assertEquals("lab slave: b1 / b = 12.8, a = 0.966", ClosedLoopPemEstimator.FASTER_THAN_SAMPLES,
                ClosedLoopPemEstimator.firstOrderForm(0.966, 12.82, -11.82));
        assertEquals(ClosedLoopPemEstimator.NOT_FIRST_ORDER, ClosedLoopPemEstimator.firstOrderForm(0.9, -4, 5));
        assertEquals("no gain", ClosedLoopPemEstimator.NOT_FIRST_ORDER, ClosedLoopPemEstimator.firstOrderForm(0.9, 1, -1));
        assertNull("not a first-order model", ClosedLoopPemEstimator.toContinuous(new double[] {0.966, 12.82, -11.82, 0}, 1, 1, 2.5));
    }
}
