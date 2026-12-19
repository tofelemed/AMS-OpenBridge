package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.contract.RoleObservation;
import org.junit.Test;

import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.structure.Phase5Samples.*;
import static org.junit.Assert.*;

/** R02 sections 8 + 12.4 (CHG-406, item M11): T20 (E09), T21 (E10) and a failed feedforward input that still drives the output. */
public class FeedforwardR02Test {
    private static final int N = 200;

    private static CplmLoopStructure ff() {
        return structure("T1", "FEEDFORWARD", "SLAVE", partner("Q1", "FF_INPUT"), null);
    }

    private static TypeAssessment run(List<CplmNormalizedSample> s) {
        return TypeEvaluator.evaluate("T1", ff(), s, Collections.emptyMap(), START, end(s.size()), null);
    }

    /** T20 / E09: feedback 40, 40, 40; FF 0, 20, 0; applied 40, 60, 40 - output travel 40 points, feedback travel 0. */
    @Test
    public void t20IntentionalFeedforwardMovementIsStillTravel() {
        double[] ffs = {0, 20, 0};
        List<CplmNormalizedSample> s = series(3, i -> with(sample("T1", i, 50, 50, 40 + ffs[i], "AUT"), MemberSignals.FF, ffs[i]));
        TypeAssessment a = run(s);
        assertEquals(40.0, a.opTravelPp, 1e-9);
        assertEquals(0.0, a.feedbackTravelPp, 1e-9);
    }

    /** T21 / E10: feedback 80 + FF 30 clipped at 100: 100 - 30 = 70 is not the feedback - no FF re-judge of G4. */
    @Test
    public void t21NoFeedforwardRejudgeWhileTheOutputIsClipped() {
        List<CplmNormalizedSample> s = series(N, i -> with(sample("T1", i, 50, 50, 100, "AUT"), MemberSignals.FF, 30 + Math.sin(i / 5.0)));
        TypeAssessment a = run(s);
        assertEquals(1.0, a.clippedShare, 1e-12);
        assertEquals("OUTPUT_CLIPPED", a.reason);
        assertNull("no decomposition from a clipped output", a.ffExplainedShare);
        assertTrue(a.flags.contains("FF_OUTPUT_CLIPPED"));
        CplmGateResult r = new CplmGateResult();
        r.gate4HighRatio = 2;
        r.gate4WarnRatio = 1;
        r.effortRatio = 3;
        assertNull("G4 keeps its own result", TypeVerdict.feedbackEffort(r, a));
    }

    /** R02 12.4: the FF transmitter failed while the feedforward is on: a command-quality issue that stays visible. */
    @Test
    public void aFailedFeedforwardInputStaysVisible() {
        List<CplmNormalizedSample> s = series(N, i -> {
            CplmNormalizedSample x = sample("T1", i, 50, 50, 40, "AUT");
            RoleObservation o = new RoleObservation();
            o.role = MemberSignals.FF;
            o.value = 12.0;
            o.quality = "BAD";
            o.sampleTsMs = x.eventTsMs;
            x.roles.put(MemberSignals.FF, o);
            return x;
        });
        TypeAssessment a = run(s);
        assertEquals(1.0, a.ffInvalidShare, 1e-12);
        assertEquals("MISSING", a.signalState);
        CplmGateResult r = new CplmGateResult();
        r.structure = a;
        TypeVerdict.finish(r, null);
        assertTrue(r.observabilityFlags.contains("FF_INPUT_INVALID_WHILE_ACTIVE"));
        assertFalse("the context status stays on the structure object", r.observabilityFlags.contains("INSUFFICIENT_STRUCTURE_CONTEXT"));
    }
}
