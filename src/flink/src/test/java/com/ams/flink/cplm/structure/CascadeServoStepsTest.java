package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.engine.SignalMath;
import org.junit.Test;

import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;

/**
 * CHG-441 (lab 20 Dec 2026, scenario cascade-sp-steps): the master's set point stepped 85 / 92 degC at a regular pace (a servo
 * test); both PVs followed the square wave, the cycle check read it as both loops cycling with the same period and the
 * cause read MASTER_TUNING_OR_DISTURBANCE. The cycle checks now read the dynamics segment's longest run with the master set
 * point steady ({@link MasterSpSteady}); a real oscillation is still found, and a constant set point reads the whole segment.
 */
public class CascadeServoStepsTest {
    static final long START = PairEvaluatorTest.T0, END = START + 4 * 3_600_000L;

    static PairTimeline timeline(CascadePlantSim.Settings st) {
        CascadePlantSim.Pair p = CascadePlantSim.run(st, START, 4 * 3600);
        return PairTimeline.of(p.slave, p.master, START, END + 1, 200.0);
    }

    /** The master's and the slave's cycle period on a run, as the pair measures read them. */
    static double[] periods(PairTimeline t, int[] run) {
        PairEligibility el = PairEligibility.of(t);
        List<CplmNormalizedSample> ms = el.masterWithin(run), ss = t.slave.subList(run[0], run[1]);
        CplmLoopDynamicsProfile md = PairEvaluator.classDefault(PairEvaluatorTest.M, t.master);
        CplmLoopDynamicsProfile sd = PairEvaluator.classDefault(PairEvaluatorTest.S, t.slave);
        return new double[]{PairSignals.cyclePeriodS(PairMeasures.pvOf(ms), SignalMath.inferSamplePeriodSec(ms), md),
                PairSignals.cyclePeriodS(PairMeasures.pvOf(ss), SignalMath.inferSamplePeriodSec(ss), sd)};
    }

    @Test
    public void servoSetPointStepsAreNotACycle() {
        CascadePlantSim.Settings st = new CascadePlantSim.Settings();
        st.spStepEveryS = 400;                   // the lab's 8 min pace sped up so the square wave sits in both class bands
        PairTimeline t = timeline(st);
        double[] whole = periods(t, PairEligibility.of(t).longest);
        assertTrue("the premise: on the whole segment the steps read as one shared cycle " + whole[0] + " / " + whole[1],
                PairSignals.samePeriod(whole[0], whole[1]));

        PairAssessment a = CascadeLabScenariosTest.judge(st);
        String d = CascadeLabScenariosTest.show(a);
        assertTrue(d, a.closedShare > 0.99);
        assertFalse(d, PairSignals.samePeriod(a.masterPeriodS, a.slavePeriodS));
        assertNotEquals(d, "MASTER_TUNING_OR_DISTURBANCE", a.cause);
        for (PairHypothesis h : a.hypotheses) assertFalse(d, java.util.Arrays.asList(h.supporting).contains("SAME_PERIOD"));
    }

    @Test
    public void aRealOscillationIsStillFoundAroundASetPointStep() {
        CascadePlantSim.Settings lab = new CascadePlantSim.Settings();
        lab.masterPb = 5;                        // the CHG-275 lab master (an 80 s swing)
        lab.masterTi = 25;
        lab.spStepEveryS = 1e9;                  // one set-point step, 85 -> 92 degC, half-way through the window
        lab.spStepFromS = 2 * 3600;
        PairAssessment a = CascadeLabScenariosTest.judge(lab);
        String d = CascadeLabScenariosTest.show(a);
        assertTrue(d, Double.isFinite(a.masterSwingPeriodS));
        assertEquals(d, "MASTER_TUNING_OR_DISTURBANCE", a.cause);
        assertEquals(d, PairEvaluatorTest.M, a.countedOnLoopId);
    }

    @Test
    public void aConstantSetPointReadsTheWholeSegmentAndAStepSplitsIt() {
        PairTimeline flat = timeline(new CascadePlantSim.Settings());
        PairEligibility el = PairEligibility.of(flat);
        assertSame("no set-point move: the segment the checks read before", el.longest, MasterSpSteady.cycleRun(flat, el));
        boolean[] steady = MasterSpSteady.mask(flat);
        assertTrue("the window's first instants are steady when nothing moved", steady[1] && steady[2]);

        CascadePlantSim.Settings one = new CascadePlantSim.Settings();
        one.spStepEveryS = 1e9;
        one.spStepFromS = 3600;                 // a step after 1 h: the 3 h after it (less the hold) is the longest steady run
        PairTimeline t = timeline(one);
        PairEligibility e = PairEligibility.of(t);
        int[] run = MasterSpSteady.cycleRun(t, e);
        assertEquals(e.longest[1], run[1]);
        long from = t.ts[run[0]] - START;
        assertTrue("from " + from + " ms", from > 3_600_000L && from <= 3_600_000L + (long) (RoleDefaults.SP_QUIET_HOLD_S * 1000) + 15_000L);
        assertFalse(steady(MasterSpSteady.mask(t), t, 3_600_000L + 30_000L));
        assertTrue(steady(MasterSpSteady.mask(t), t, 3_600_000L - 30_000L));
        PairTimeline none = PairTimeline.of(t.slave, java.util.Collections.<CplmNormalizedSample>emptyList(), START, END + 1, 200.0);
        assertNull("no master sample: no segment, nothing to read", MasterSpSteady.cycleRun(none, PairEligibility.of(none)));
    }

    private static boolean steady(boolean[] mask, PairTimeline t, long afterStartMs) {
        for (int i = 0; i < t.size(); i++) if (t.ts[i] - START >= afterStartMs) return mask[i];
        return false;
    }
}
