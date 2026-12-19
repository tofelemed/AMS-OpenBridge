package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;
import org.junit.Test;

import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertTrue;

/**
 * CHG-274 / CHG-275: the lab's Phase 2 cascade scenarios (18 Dec 2026) as unit tests, on the Java port of the test plant
 * ({@link CascadePlantSim}), 4 h windows judged from the slave's side (the master's side gives the same pair record,
 * PairEvaluatorTest). On the Phase 2 code the closed cascade's slave valve shape was never evaluated (its SP quiet 0 %)
 * and the badly tuned master read SLAVE_LIMITED_OR_NOT_FOLLOWING.
 */
public class CascadeLabScenariosTest {
    static PairAssessment judge(CascadePlantSim.Settings st) {
        long start = PairEvaluatorTest.T0, end = start + 4 * 3_600_000L;
        CascadePlantSim.Pair p = CascadePlantSim.run(st, start, 4 * 3600);
        Map<String, List<CplmNormalizedSample>> peers = new HashMap<>();
        peers.put(PairEvaluatorTest.M, p.master);
        return PairEvaluator.evaluate(PairEvaluatorTest.S, PairEvaluatorTest.structure(PairEvaluatorTest.S, PairEvaluatorTest.SLAVE),
                p.slave, peers, start, end + 1, "4h", null, PairHealthInput.NONE);
    }

    static String show(PairAssessment a) {
        return String.format("cause=%s (%s) quiet=%.3f mask=%.2f mP=%.0f sP=%.0f swingP=%.0f swing=%.2f lim=%.3f limSwing=%.3f "
                        + "follow=%s out=%.3f calm=%.3f vp=%s shape=%s ratio=%s", a.cause, a.causeReason, a.spQuietShare,
                a.slaveValveMaskShare, a.masterPeriodS, a.slavePeriodS, a.masterSwingPeriodS, a.masterSwingShare, a.slaveLimitedShare,
                a.slaveLimitedSwingShare, a.followState, a.followOutsideShare, a.followOutsideCalmShare, a.slaveVpState,
                a.slaveShapeState, a.speedRatioState);
    }

    static CascadePlantSim.Settings sticky(boolean vp) {
        CascadePlantSim.Settings s = new CascadePlantSim.Settings();
        s.stickBand = 8;
        s.jump = 3;
        s.publishVp = vp;
        return s;
    }

    /** CHG-274: closed all the time, SP quiet almost never - the valve shape is now judged (it was NOT_EVALUATED). */
    @Test
    public void aClosedCascadesSlaveValveShapeIsJudged() {
        PairAssessment a = judge(sticky(false));
        String d = show(a);
        assertTrue(d, a.closedShare > 0.99);
        assertTrue(d, a.spQuietShare < 0.10);
        assertTrue(d, a.slaveValveMaskShare >= RoleDefaults.MASK_FULL_SHARE);       // the first instant has no partner yet
        assertNotEquals(d, "NOT_EVALUATED", a.slaveShapeState);
    }

    /** The sticking slave valve with its positioner read: VP lags OP (the stick-slip model), cause SLAVE_VALVE on the slave. */
    @Test
    public void aStickingSlaveValveIsTheCause() {
        PairAssessment a = judge(sticky(true));
        String d = show(a);
        assertEquals(d, "VP_NOT_FOLLOWING", a.slaveVpState);
        assertEquals(d, "SLAVE_VALVE", a.cause);
        assertEquals(d, PairEvaluatorTest.S, a.countedOnLoopId);
    }

    /** CHG-275, the lab scenario (master PB 5, Ti 25: an 80 s swing) and a slow master (a 400 s swing): master tuning. */
    @Test
    public void aSwingingMasterIsMasterTuningNotSlaveLimited() {
        CascadePlantSim.Settings lab = new CascadePlantSim.Settings();
        lab.masterPb = 5;
        lab.masterTi = 25;
        CascadePlantSim.Settings slow = new CascadePlantSim.Settings();
        slow.masterPb = 8;
        slow.masterTi = 40;
        slow.masterTau = 400;
        slow.masterDead = 60;
        for (CascadePlantSim.Settings st : new CascadePlantSim.Settings[]{lab, slow}) {
            PairAssessment a = judge(st);
            String d = show(a);
            assertTrue(d, a.slaveLimitedSwingShare >= RoleDefaults.SLAVE_LIMITED_MIN_SHARE);
            assertEquals(d, "MASTER_TUNING_OR_DISTURBANCE", a.cause);
            assertEquals(d, PairEvaluatorTest.M, a.countedOnLoopId);
        }
    }

    /** A slave pinned at its limit by its supply stays SLAVE_LIMITED; a healthy pair is never blamed on the slave. */
    @Test
    public void aSlaveAtItsLimitAndAHealthyPairKeepTheirCause() {
        CascadePlantSim.Settings lim = new CascadePlantSim.Settings();
        lim.capacity = 0.55;
        PairAssessment a = judge(lim);
        assertEquals(show(a), "SLAVE_LIMITED_OR_NOT_FOLLOWING", a.cause);

        PairAssessment h = judge(new CascadePlantSim.Settings());
        String d = show(h);
        assertEquals(d, 0.0, h.slaveLimitedShare, 1e-9);
        assertTrue(d, !h.cause.startsWith("SLAVE_"));
    }
}
