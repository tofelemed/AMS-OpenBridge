package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.cascade.CascadeResponseRules;
import com.ams.flink.cplm.response.cascade.PairModelNote;
import com.ams.flink.cplm.response.cascade.RoleInput;
import com.ams.flink.cplm.response.cascade.SpeedRatio;
import com.ams.flink.cplm.response.controller.ControllerSnapshot;
import com.ams.flink.cplm.response.event.EventType;
import com.ams.flink.cplm.response.event.ResponseEvent;
import com.ams.flink.cplm.response.metrics.EventDataset;
import com.ams.flink.cplm.response.model.ModelFamily;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Random;
import java.util.function.DoubleUnaryOperator;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-442 (lab 20 Dec 2026, cascade-sp-steps: the pair read INNER_MODEL_MISSING): a cascade slave in CAS takes its set point
 * from the master, which writes it all the time. Its set-point step event used to be superseded by every further master move,
 * so it never closed COMPLETE and no inner model was fitted. Now the first further move turns it into a ROUTINE_IDENTIFICATION
 * window from the same step, fitted SP-excited with the closed-loop method; a clean step that settles stays a CASCADE_SP_STEP;
 * a slave with no set-point excitation gets no model.
 */
public class CascadeSlaveRoutineWindowTest {
    /** The slave's process: a flow loop, gain 1, lag 10 s, dead time 2 s (LoopSim's Euler PI loop on a 1 s grid). */
    private static final double K = 1.0, TAU = 10, THETA = 2;

    private static ResponseJobConfig cfg() {
        ResponseJobConfig c = new ResponseJobConfig();
        c.preSupportS = 60;
        c.minCaptureS = 120;
        c.maxCaptureS = 900;
        c.tailDwellS = 60;
        c.stableBandEu = 0.6;
        c.stepMinInputEu = 1.0;
        c.eventDwellS = 15;
        c.delayGridS = 5;
        c.thetaMaxS = 30;
        c.tauMaxS = 300;
        c.fitBudgetMs = 60_000;
        return c;
    }

    /** The master's output as the slave set point: 50, a step to 55 at 300 s, then a new level every 45 s until 1100 s. */
    static double movingSp(double t) {
        if (t < 300) return 50;
        if (t >= 1100) return 56;
        double[] levels = {55, 58, 54, 57, 52, 56, 59, 53, 57, 54, 58, 55, 52, 56, 59, 54, 57, 53};
        return levels[(int) ((t - 300) / 45) % levels.length];
    }

    private static CplmNormalizedSample sample(double tS, double pv, double sp, double op, String mode) {
        CplmNormalizedSample x = new CplmNormalizedSample();
        x.loopId = "FIC1";
        x.loopType = "FIC";
        x.eventTsMs = (long) (tS * 1000);
        x.pv = pv;
        x.sp = sp;
        x.op = op;
        x.mode = mode;
        x.quality = "GOOD";
        return x;
    }

    /** The slave's PI loop on {@code sp(t)} for {@code endS} seconds through one capture; returns what it closed. */
    static List<ResponseCapture.Closed> run(ResponseCapture cap, DoubleUnaryOperator sp, double endS, RoleInput role, String mode) {
        LoopSim.Pi p = new LoopSim.Pi(K, TAU, THETA, 0.6, 10, 50);
        Random noise = new Random(7);
        List<ResponseCapture.Closed> closed = new ArrayList<>();
        for (int t = 0; t <= endS; t++) {
            double r = sp.applyAsDouble(t);
            p.step(r, true, Double.NaN);
            closed.addAll(cap.onSample(sample(t, p.y + 0.02 * noise.nextGaussian(), r, p.u, mode), false, role));
        }
        return closed;
    }

    private static RoleInput slaveInCas(ResponseJobConfig c) {
        return CascadeResponseRules.input(CascadeMasterOuterModelTest.SLAVE, "CAS", "AUT", c);
    }

    @Test
    public void aSlaveWhoseSetPointKeepsMovingGetsARoutineWindowAndAnInnerModel() {
        ResponseJobConfig c = cfg();
        ResponseCapture cap = new ResponseCapture("FIC1", c);
        List<ResponseCapture.Closed> closed = run(cap, CascadeSlaveRoutineWindowTest::movingSp, 1000, slaveInCas(c), "CAS");
        assertTrue("two closed: " + closed.size(), closed.size() >= 2);
        ResponseEvent step = closed.get(0).event, window = closed.get(1).event;
        assertEquals(EventType.CASCADE_SP_STEP, step.type);
        assertEquals("the step event is no single step any more", "SUPERSEDED_BY_EVENT", step.censorReason);
        assertEquals(EventType.ROUTINE_IDENTIFICATION, window.type);
        assertEquals("the window starts at the same first step", step.t0Ms, window.t0Ms, 0);
        assertEquals(300_000.0, window.t0Ms, 0);
        assertEquals("never superseded: complete at its full length", "COMPLETE", window.captureState);
        assertEquals((300 + ResponseJobConfig.ROUTINE_WINDOW_S_DEFAULT) * 1000, window.tEndMs, 0);
        assertTrue("it carries the master's moves: " + window.inputSequence.size(), window.inputSequence.size() >= 2);
        assertEquals("the slave keeps its own valve path", "OP_TO_PV", window.pathId);

        G12Result g = new ResponseEvaluator(c).evaluate(closed.get(1), ModelFamily.FOPDT, null, 0, ControllerSnapshot.unknown(),
                1_797_000_000_000L, "LIVE", "", 0).result;
        assertEquals("the closed-loop method", "PEM_REQUIRED_FOR_CLOSED_LOOP", g.subgates.get("D").outputs.get("legality"));
        assertEquals("ROUTINE_IDENTIFICATION", g.subgates.get("B").outputs.get("event_type"));
        assertEquals("an inner model: " + g.subgates.get("D").outputs, "CANDIDATE", g.modelState);
        assertEquals("process gain", K, g.metrics.get("process_gain").value, 0.15);
        double tau = g.metrics.get("time_constant").value, theta = g.metrics.get("dead_time").value;
        assertTrue("time constant " + tau, tau > 6 && tau < 14);
        assertTrue("dead time " + theta, theta >= 0 && theta <= 6);

        // the inner model reaches the pair and the speed ratio resolves (no INNER_MODEL_MISSING)
        PairModelNote inner = PairModelNote.of(g, "7f1c", "SLAVE", "TIC1");
        assertNotNull(inner);
        PairModelNote outer = new PairModelNote();
        outer.role = "MASTER";
        outer.pathId = "SLAVE_SP_TO_PV";                                       // CHG-446: the master's model against the slave set point
        outer.deadTimeS = 10;
        outer.timeConstantS = 120;
        outer.sampleGridS = 1;
        SpeedRatio ratio = SpeedRatio.of(inner, outer);
        assertNull("resolved: " + ratio.reason, ratio.reason);
        assertTrue("outer / inner " + ratio.ratio, ratio.ratio > 5);
    }

    @Test
    public void theSameSetPointOnAStandaloneLoopKeepsTheSupersedeRule() {
        // no role: the standalone rule, unchanged - each further step supersedes the last (SERVO_STEP), no routine window
        ResponseCapture cap = new ResponseCapture("FIC1", cfg());
        run(cap, CascadeSlaveRoutineWindowTest::movingSp, 1000, null, "AUT");
        List<ResponseEvent> events = cap.machine().events();
        assertTrue(events.size() >= 3);
        assertEquals(EventType.SERVO_STEP, events.get(0).type);
        assertEquals("SUPERSEDED_BY_EVENT", events.get(0).censorReason);
        for (ResponseEvent e : events) assertFalse("no routine window off a slave in CAS", e.type == EventType.ROUTINE_IDENTIFICATION);
    }

    @Test
    public void aCleanStepThatSettlesStaysACascadeSetPointStep() {
        ResponseJobConfig c = cfg();
        ResponseCapture cap = new ResponseCapture("FIC1", c);
        List<ResponseCapture.Closed> closed = run(cap, t -> t < 300 ? 50 : 55, 800, slaveInCas(c), "CAS");
        assertEquals(1, closed.size());
        assertEquals(EventType.CASCADE_SP_STEP, closed.get(0).event.type);
        assertEquals("COMPLETE", closed.get(0).event.captureState);
    }

    @Test
    public void aSlaveWithoutSetPointExcitationGetsNoModel() {
        // the set point never moves: no event
        ResponseJobConfig c = cfg();
        ResponseCapture cap = new ResponseCapture("FIC1", c);
        run(cap, t -> 50, 900, slaveInCas(c), "CAS");
        assertTrue("no event: " + cap.machine().events().size(), cap.machine().events().isEmpty());

        // a window whose set point holds still: the closed-loop method finds no reference excitation - no model, named
        int n = 400;
        double[] t = new double[n], y = new double[n], r = new double[n], u = new double[n];
        boolean[] v = new boolean[n];
        Random rnd = new Random(3);
        for (int i = 0; i < n; i++) {
            t[i] = i;
            r[i] = 50;
            u[i] = 50 + 2 * Math.sin(i / 15.0);
            y[i] = 50 + 0.05 * rnd.nextGaussian();
            v[i] = true;
        }
        ResponseEvent e = new ResponseEvent(ResponseEvent.idFor("FIC1", 60_000, EventType.ROUTINE_IDENTIFICATION, "h"), "FIC1",
                EventType.ROUTINE_IDENTIFICATION, "OP_TO_PV", 60_000, 50, 50, Collections.singletonList(new double[] {60_000, 50}));
        e.tEndMs = (n - 1) * 1000.0;
        e.captureState = "COMPLETE";
        ResponseCapture.Closed flat = new ResponseCapture.Closed(e, new EventDataset(t, y, r, u, v, 60, n - 1), 50, 50, 50, null,
                "OP_ASSUMED_APPLIED", true, null, true);
        G12Result g = new ResponseEvaluator(c).evaluate(flat, ModelFamily.FOPDT, null, 0, ControllerSnapshot.unknown(),
                1_797_000_000_000L, "LIVE", "", 0).result;
        assertEquals("NONE", g.modelState);
        assertEquals("NO_EXCITATION", g.subgates.get("D").state);
        assertEquals("NO_REFERENCE_EXCITATION", g.subgates.get("D").outputs.get("reason"));
    }

    @Test
    public void theWindowLengthIsASettingOutsideTheDefaultHash() {
        ResponseJobConfig d = ResponseJobConfig.fromArgs(new String[0]);
        assertEquals(600, d.routineWindowS, 0);
        ResponseJobConfig longer = ResponseJobConfig.fromArgs(new String[] {"--g12-routine-window-s", "900"});
        assertEquals(900, longer.routineWindowS, 0);
        assertEquals(900, longer.copy().routineWindowS, 0);
        assertFalse("a non-default window names its results", d.bundleHash().equals(longer.bundleHash()));
        ResponseJobConfig same = ResponseJobConfig.fromArgs(new String[] {"--g12-routine-window-s", "600"});
        assertEquals("the default keeps every existing hash", d.bundleHash(), same.bundleHash());
    }
}
