package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.junit.Test;

import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.Map;

import static com.ams.flink.cplm.structure.Phase5Samples.*;
import static org.junit.Assert.*;

/**
 * R02 section 11 (CHG-405 / CHG-409, items H7 + L4): controller attribution suppressed for the unselected controller, the
 * shared actuator judged once whatever is selected (E11, T22), an unselected transmitter fault kept visible (T23), selector
 * switches / dwell / chatter, and no blame when the selection is not known (D08).
 */
public class OverrideR02Test {
    private static final int N = 200;

    /** Candidate A (owner: first by loop id) with partner B, LOW selector. */
    private static CplmLoopStructure over(String self, String other) {
        return structure(self, "OVERRIDE", "CANDIDATE", partner(other, "CANDIDATE"), "{\"selector\":\"LOW\"}");
    }

    /** E11: A = 60 not selected, B = 40 selected, valve position 35 (both loops read the shared valve). */
    private static TypeAssessment e11(double vp) {
        List<CplmNormalizedSample> a = series(N, i -> {
            CplmNormalizedSample s = with(sample("A", i, 80, 50, 60, "AUT"), MemberSignals.SEL, 0.0);
            s.vp = vp;
            return s;
        });
        List<CplmNormalizedSample> b = series(N, i -> with(sample("B", i, 50, 50, 40, "AUT"), MemberSignals.SEL, 1.0));
        Map<String, List<CplmNormalizedSample>> peers = Collections.singletonMap("B", b);
        return TypeEvaluator.evaluate("A", over("A", "B"), a, peers, START, end(N), null);
    }

    @Test
    public void e11TheSharedActuatorResidualIsAgainstTheAppliedSelectedCommand() {
        TypeAssessment a = e11(35);
        assertEquals("A", a.actuatorOwnerLoopId);
        assertEquals("SELECTED_FLAG", a.appliedCommandSource);
        assertEquals(-5.0, a.actuatorResidualMeanPp, 1e-9);
        assertEquals("NOT_SELECTED", a.ownExclusion);
        assertEquals(Arrays.asList("B"), TypeEvaluator.wantedPartners("A", over("A", "B")));
        assertTrue("only the owner wants the other candidates", TypeEvaluator.wantedPartners("B", over("B", "A")).isEmpty());
    }

    /** T22: unselected controller + shared actuator deviation - no tuning blame on A, the actuator finding is kept. */
    @Test
    public void t22NoTuningBlameButTheActuatorEvidenceIsKept() {
        TypeAssessment a = e11(20);                                       // 20 pp below the applied 40
        assertEquals("VP_NOT_FOLLOWING", a.actuatorState);
        assertEquals(TypeAttribution.SHARED_VALVE, a.findingValve);
        CplmGateResult r = new CplmGateResult();
        r.loopId = "A";
        r.structure = a;
        assertTrue(TypeVerdict.excluded(r));
        TypeVerdict.exclude(r);
        assertEquals("EXCLUDED_NOT_SELECTED", r.diagnosis);
        TypeAttribution.apply(r);
        assertEquals("the valve is judged whatever controller is selected", "DETECTED_FINAL_ELEMENT_NONLINEARITY", r.diagnosis);
        assertTrue(r.recommendation, r.recommendation.contains("shared valve does not follow the selected command"));
        // the other candidate never judges the actuator: one valve, one issue
        List<CplmNormalizedSample> b = series(N, i -> with(sample("B", i, 50, 50, 40, "AUT"), MemberSignals.SEL, 1.0));
        TypeAssessment other = TypeEvaluator.evaluate("B", over("B", "A"), b, Collections.emptyMap(), START, end(N), null);
        assertEquals("A", other.actuatorOwnerLoopId);
        assertNull(other.actuatorState);
        assertNull(other.finding);
    }

    /** T23: the unselected candidate's transmitter fails - a readiness issue that stays visible. */
    @Test
    public void t23AnUnselectedTransmitterFaultStaysVisible() {
        List<CplmNormalizedSample> s = series(N, i -> {
            CplmNormalizedSample x = with(sample("B", i, 50, 50, 40, "AUT"), MemberSignals.SEL, 0.0);
            x.quality = "BAD";
            return x;
        });
        TypeAssessment a = TypeEvaluator.evaluate("B", over("B", "A"), s, Collections.emptyMap(), START, end(N), null);
        assertEquals(1.0, a.unselectedPvInvalidShare, 1e-12);
        CplmGateResult r = new CplmGateResult();
        r.structure = a;
        TypeVerdict.exclude(r);
        TypeVerdict.finish(r, null);
        assertTrue(r.observabilityFlags.contains("OVERRIDE_UNSELECTED_PV_INVALID"));
        assertTrue(r.recommendation, r.recommendation.contains("check the transmitter"));
    }

    /** L4: switch count, rate, dwell and chatter per window. */
    @Test
    public void l4SelectorSwitchesDwellAndChatter() {
        // selected for 10 samples (50 s), then not for 10, ... over 200 samples (1000 s): 19 switches
        List<CplmNormalizedSample> s = series(N, i -> with(sample("A", i, 50, 50, 40, "AUT"), MemberSignals.SEL, (i / 10) % 2 == 0 ? 1.0 : 0.0));
        TypeAssessment a = TypeEvaluator.evaluate("A", over("A", "B"), s, Collections.emptyMap(), START, end(N), null);
        assertEquals(19, (int) a.selectorSwitches);
        assertEquals(19 / (1000.0 / 3600.0), a.switchesPerHour, 1e-9);
        assertEquals(50.0, a.minDwellS, 1e-9);
        assertEquals(50.0, a.meanDwellS, 1e-9);
        assertTrue(a.flags.contains("OVERRIDE_SELECTOR_CHATTER"));
    }

    /** D08: no selected flag at all - the controller is not known to be selected: no controller blame, no exclusion. */
    @Test
    public void withoutTheSelectedFlagTheControllerIsNotBlamed() {
        List<CplmNormalizedSample> s = series(N, i -> sample("A", i, 50, 50, 40, "AUT"));
        TypeAssessment a = TypeEvaluator.evaluate("A", over("A", "B"), s, Collections.emptyMap(), START, end(N), null);
        assertEquals("INSUFFICIENT_STRUCTURE_CONTEXT", a.contextStatus);
        assertEquals("SELECTION_UNKNOWN", TypeVerdict.blocked(a, RoleApplicability.Check.EFFORT));
        assertEquals("SELECTION_UNKNOWN", TypeVerdict.blocked(a, RoleApplicability.Check.CONTROL_ERROR));
        assertNull(TypeVerdict.blocked(a, RoleApplicability.Check.MODE));
        CplmGateResult r = new CplmGateResult();
        r.structure = a;
        r.gate3Status = "WARN";
        r.gate4Status = "STRONG";
        TypeVerdict.finish(r, null);
        assertEquals(RoleVerdict.NA, r.gate3Status);
        assertEquals(RoleVerdict.NA, r.gate4Status);
        assertFalse("the context status stays on the structure object", r.observabilityFlags.contains("INSUFFICIENT_STRUCTURE_CONTEXT"));
    }
}
