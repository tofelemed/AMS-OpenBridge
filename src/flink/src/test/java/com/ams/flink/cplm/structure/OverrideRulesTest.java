package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.junit.Test;

import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.structure.Phase5Samples.*;
import static org.junit.Assert.*;

/** CHG-362 (loop types Phase 5, item 5.4): judged only while selected; not selected is never a fault. */
public class OverrideRulesTest {
    private static final int N = 200;

    private static CplmLoopStructure override() {
        return structure("F1", "OVERRIDE", "CANDIDATE", partner("P1", "CANDIDATE"), "{\"selector\":\"low\"}");
    }

    private static TypeAssessment run(double selectedShare) {
        int sel = (int) Math.round(N * selectedShare);
        List<CplmNormalizedSample> s = series(N, i -> with(sample("F1", i, i < sel ? 50 : 70, 50, 40, "AUT"),
                MemberSignals.SEL, i < sel ? 1.0 : 0.0));
        return TypeEvaluator.evaluate("F1", override(), s, Collections.emptyMap(), START, end(N), null);
    }

    @Test
    public void aCandidateNeverSelectedIsExcludedNotFaulted() {
        TypeAssessment a = run(0.0);
        assertEquals("NOT_SELECTED", a.ownExclusion);
        assertEquals("SELECTED:P1", a.reason);
        assertEquals("LOW", a.selector);
        assertEquals(1.0, a.notSelectedShare, 1e-12);
        assertTrue(TypeVerdict.active(a));
    }

    @Test
    public void aCandidateSelectedThroughoutIsJudgedAsToday() {
        TypeAssessment a = run(1.0);
        assertNull(a.ownExclusion);
        assertNull("no per-sample cut needed", a.ownMaskedSamples);
        for (RoleApplicability.Check c : RoleApplicability.Check.values()) assertNull(c.name(), TypeVerdict.blocked(a, c));
    }

    @Test
    public void partlySelectedJudgesTheErrorOnTheSelectedSamplesOnly() {
        TypeAssessment a = run(0.8);
        assertNull("judged 80 % >= 70 %", a.ownExclusion);
        assertEquals(160, (int) a.ownMaskedSamples);
        assertEquals("the not-selected error (70 against 50) does not count", 1.0, a.ownMaskedGoodErrorPct, 1e-12);
        assertEquals("ROLE_MASK_NOT_SELECTED", TypeVerdict.blocked(a, RoleApplicability.Check.OSCILLATION));
        assertEquals("ROLE_MASK_NOT_SELECTED", TypeVerdict.blocked(a, RoleApplicability.Check.VALVE_SHAPE));
        assertEquals("ROLE_MASK_NOT_SELECTED", TypeVerdict.blocked(a, RoleApplicability.Check.REGION_LIMITS));
        assertTrue(a.flags.contains("OVERRIDE_SWITCHED"));
    }

    @Test
    public void withoutTheSelectedFlagTheLoopIsJudgedAsToday() {
        List<CplmNormalizedSample> s = series(N, i -> sample("F1", i, 50, 50, 40, "AUT"));
        TypeAssessment a = TypeEvaluator.evaluate("F1", override(), s, Collections.emptyMap(), START, end(N), null);
        assertEquals("MISSING", a.signalState);
        assertNull(a.ownExclusion);
        assertFalse(TypeVerdict.active(a));
    }
}
