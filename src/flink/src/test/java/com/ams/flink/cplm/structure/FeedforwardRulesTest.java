package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.junit.Test;

import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.structure.Phase5Samples.*;
import static org.junit.Assert.*;

/** CHG-363 (loop types Phase 5, item 5.5): effort and valve checks minus the feedforward part. */
public class FeedforwardRulesTest {
    private static final int N = 400;

    private static CplmLoopStructure ff() {
        return structure("T1", "FEEDFORWARD", "SLAVE", partner("Q1", "FF_INPUT"), null);
    }

    private static double ffPart(int i) {
        return 10.0 * Math.sin(i / 20.0);
    }

    @Test
    public void theFeedforwardPartExplainsTheOutputMoves() {
        List<CplmNormalizedSample> s = series(N, i -> with(sample("T1", i, 100, 100, 50 + ffPart(i) + 0.2 * Math.sin(i / 3.0), "AUT"),
                MemberSignals.FF, ffPart(i)));
        TypeAssessment a = TypeEvaluator.evaluate("T1", ff(), s, Collections.emptyMap(), START, end(N), null);
        assertEquals("OK", a.signalState);
        assertTrue(a.ffExplainedShare > 0.99);
        assertTrue(a.feedbackEffortFactor < 0.05);
        assertTrue(a.ffQuietShare < 0.5);
        assertTrue(a.flags.contains("FF_DRIVES_OUTPUT"));
        assertEquals("valve shape waits for a quiet feedforward", "ROLE_MASK_FF_MOVING",
                TypeVerdict.blocked(a, RoleApplicability.Check.VALVE_SHAPE));
    }

    @Test
    public void feedforwardSwitchedOffCountsAsNoPart() {
        List<CplmNormalizedSample> s = series(N, i -> with(with(sample("T1", i, 100, 100, 50 + 0.2 * Math.sin(i / 3.0), "AUT"),
                MemberSignals.FF, ffPart(i)), MemberSignals.FF_ON, 0.0));
        TypeAssessment a = TypeEvaluator.evaluate("T1", ff(), s, Collections.emptyMap(), START, end(N), null);
        assertEquals(0.0, a.ffOnShare, 1e-12);
        assertEquals(0.0, a.ffExplainedShare, 1e-9);
        assertEquals(1.0, a.ffQuietShare, 1e-12);
        assertNull(TypeVerdict.blocked(a, RoleApplicability.Check.VALVE_SHAPE));
    }

    @Test
    public void withoutTheSignalNothingChanges() {
        List<CplmNormalizedSample> s = series(N, i -> sample("T1", i, 100, 100, 50, "AUT"));
        TypeAssessment a = TypeEvaluator.evaluate("T1", ff(), s, Collections.emptyMap(), START, end(N), null);
        assertEquals("MISSING", a.signalState);
        assertEquals("FEEDFORWARD_SIGNAL_MISSING", a.reason);
        assertFalse(TypeVerdict.active(a));
    }
}
