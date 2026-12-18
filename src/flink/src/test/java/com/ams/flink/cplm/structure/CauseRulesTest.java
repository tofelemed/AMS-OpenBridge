package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.structure.CauseRules.Cause;
import org.junit.Test;

import java.util.concurrent.atomic.AtomicInteger;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-269: the SME cause rules in their order - each rule is tested with every LATER rule's condition also true, so the
 * first that fits must win; and each with its counted / affected loop (one problem per pair, CHG-270).
 */
public class CauseRulesTest {
    static final String M = "TIC10403", S = "FIC10401";

    /** A closed pair where every rule's condition holds at once. */
    static PairAssessment everything() {
        PairAssessment a = new PairAssessment();
        a.masterLoopId = M;
        a.slaveLoopId = S;
        a.closedShare = 0.97;
        a.masterBadShare = 0.6;                       // 1
        a.slaveVpState = "VP_NOT_FOLLOWING";          // 3
        a.slaveCyclesAlone = "TRUE";                  // 4
        a.slaveLimited = true;                        // 5
        a.followState = "FOLLOWS";
        a.speedRatioState = "POOR";                   // 6
        a.speedRatio = 2.0;
        a.masterPeriodS = 300;                        // 7
        a.slavePeriodS = 310;
        return a;
    }

    static PairAssessment decide(PairAssessment a, boolean shape) {
        CauseRules.decide(a, PairHealthInput.NONE, 0, 1, () -> shape);
        return a;
    }

    @Test
    public void theRulesRunInTheSmeOrder() {
        PairAssessment a = decide(everything(), true);
        assertEquals(Cause.INSTRUMENT, Cause.valueOf(a.cause));
        assertEquals(M, a.countedOnLoopId);

        a = everything();
        a.masterBadShare = 0;
        a.closedShare = 0.85;
        assertEquals(Cause.CASCADE_NOT_CLOSED, Cause.valueOf(decide(a, true).cause));
        assertFalse("only the state is shown", a.problemExists);
        assertNull(a.countedOnLoopId);

        a = everything();
        a.masterBadShare = 0;
        assertEquals(Cause.SLAVE_VALVE, Cause.valueOf(decide(a, true).cause));

        a = everything();
        a.masterBadShare = 0;
        a.slaveVpState = "VP_FOLLOWS";
        assertEquals("the shape evidence alone", Cause.SLAVE_VALVE, Cause.valueOf(decide(a, true).cause));

        a = everything();
        a.masterBadShare = 0;
        a.slaveVpState = "NO_VP";
        assertEquals(Cause.SLAVE_CYCLES, Cause.valueOf(decide(a, false).cause));

        a = everything();
        a.masterBadShare = 0;
        a.slaveVpState = "NO_VP";
        a.slaveCyclesAlone = "FALSE";
        assertEquals(Cause.SLAVE_LIMITED_OR_NOT_FOLLOWING, Cause.valueOf(decide(a, false).cause));

        a.slaveLimited = false;
        a.followState = "NOT_FOLLOWING";
        a.cause = null;
        assertEquals(Cause.SLAVE_LIMITED_OR_NOT_FOLLOWING, Cause.valueOf(decide(a, false).cause));

        a = everything();
        a.masterBadShare = 0;
        a.slaveVpState = "NO_VP";
        a.slaveCyclesAlone = "NOT_RESOLVABLE";
        a.slaveLimited = false;
        assertEquals(Cause.TOO_CLOSE_IN_SPEED, Cause.valueOf(decide(a, false).cause));
        assertEquals("counted on the master (its tuning is the remedy)", M, a.countedOnLoopId);

        a.speedRatioState = "GOOD";
        assertEquals(Cause.MASTER_TUNING_OR_DISTURBANCE, Cause.valueOf(decide(a, false).cause));
        assertEquals(M, a.countedOnLoopId);
        assertEquals(S, a.affectedLoopId);

        a.slavePeriodS = 900;                         // not the same period
        assertEquals(Cause.NOT_DECIDED, Cause.valueOf(decide(a, false).cause));
        assertEquals("not decided: counted once, on the slave", S, a.countedOnLoopId);
        assertNull(a.causeLoopId);
        assertTrue(a.problemExists);
    }

    @Test
    public void eachCauseNamesTheLoopItIsCountedOn() {
        PairAssessment a = everything();
        a.masterBadShare = 0;
        a.slaveBadShare = 0.7;
        decide(a, false);
        assertEquals("the slave's measurement first", S, a.countedOnLoopId);
        assertEquals(M, a.affectedLoopId);

        a = everything();
        a.masterBadShare = 0;
        decide(a, false);
        assertEquals(S, a.causeLoopId);
        assertEquals(S, a.countedOnLoopId);
        assertEquals(M, a.affectedLoopId);
    }

    @Test
    public void aHealthyClosedPairHasNoPairProblem() {
        PairAssessment a = new PairAssessment();
        a.masterLoopId = M;
        a.slaveLoopId = S;
        a.closedShare = 1.0;
        a.followState = "FOLLOWS";
        a.speedRatioState = "POOR";                   // a poor ratio alone is not a problem the pair shows
        AtomicInteger shapeCalls = new AtomicInteger();
        CauseRules.decide(a, PairHealthInput.NONE, 0, 1, () -> shapeCalls.incrementAndGet() > 0);
        assertEquals(Cause.NO_PAIR_PROBLEM, Cause.valueOf(a.cause));
        assertFalse(a.problemExists);
        assertNull(a.countedOnLoopId);
        assertEquals("the costly shape check never runs without a problem", 0, shapeCalls.get());
    }

    @Test
    public void theHealthHookDecidesRuleOne() {
        PairAssessment a = everything();
        a.masterBadShare = 0;
        PairHealthInput slaveFault = (loop, start, end) ->
                S.equals(loop) ? PairHealthInput.Validity.INVALID : PairHealthInput.Validity.VALID;
        CauseRules.decide(a, slaveFault, 0, 1, () -> true);
        assertEquals(Cause.INSTRUMENT, Cause.valueOf(a.cause));
        assertEquals(S, a.countedOnLoopId);
        PairHealthInput unknown = (loop, start, end) -> PairHealthInput.Validity.UNKNOWN;
        a = everything();
        a.masterBadShare = 0;
        CauseRules.decide(a, unknown, 0, 1, () -> true);
        assertEquals("unknown health is never a fault", Cause.SLAVE_VALVE, Cause.valueOf(a.cause));
    }
}
