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

/**
 * R02 section 10 + 12.1 (CHG-400 / CHG-401 / CHG-404; H2, H3, M10): split-range acceptance tests T16-T19 and T24 (E06-E08,
 * E12), the unconfirmed VP branch (D06) and more than two valves.
 */
public class SplitRangeR02Test {
    private static final int N = 240;

    private static CplmLoopStructure split(String settings) {
        return structure("P1", "SPLIT_RANGE", "MASTER", null, settings);
    }

    private static TypeAssessment run(CplmLoopStructure st, List<CplmNormalizedSample> s) {
        return TypeEvaluator.evaluate("P1", st, s, Collections.emptyMap(), START, end(s.size()), null);
    }

    private static TypeAssessment.Valve valve(TypeAssessment a, String v) {
        for (TypeAssessment.Valve x : a.valves) if (v.equals(x.valve)) return x;
        throw new AssertionError(v);
    }

    /** E06 sample: VP = valve A at its own command, vp_b = valve B at its own command. */
    private static CplmNormalizedSample e06(int i, double op) {
        CplmNormalizedSample s = sample("P1", i, 5, 5, op, "AUT");
        s.vp = Math.max(0, Math.min(100, 2 * op));
        return with(s, MemberSignals.VP_B, Math.max(0, Math.min(100, 2 * (op - 50))));
    }

    /** T16 / E06: parent travel 4; each valve's demanded travel 4; valve A at 100 % is no whole-loop limit. */
    @Test
    public void t16ParentTravelIsNotBranchDuty() {
        double[] ops = {49, 51, 49};
        List<CplmNormalizedSample> s = series(3, i -> e06(i, ops[i]));
        TypeAssessment a = run(split(BranchMapTest.E06.replace("}", ",\"vpBranch\":\"A\"}")), s);
        assertEquals(4.0, a.parentTravelPp, 1e-9);
        assertEquals(4.0, valve(a, "A").demandedTravelPp, 1e-9);
        assertEquals(4.0, valve(a, "B").demandedTravelPp, 1e-9);
        assertEquals("both valves available: no capacity limit", 0.0, a.capacityLimitedShare, 1e-12);
        assertFalse(a.flags.contains("SPLIT_CAPACITY_LIMITED"));
        assertNull(a.finding);
    }

    /** T17 / E07: heater closed at OP >= 45, cooler closed at OP <= 55; OP 47..53 is the designed gap - no stiction. */
    @Test
    public void t17ADesignedGapIsNotStiction() {
        String gap = "{\"aClosedAt\":45,\"aOpenAt\":0,\"bClosedAt\":55,\"bOpenAt\":100,\"splitDeadBand\":0,\"vpBranch\":\"A\"}";
        List<CplmNormalizedSample> s = series(N, i -> {
            CplmNormalizedSample x = sample("P1", i, 5, 5, 47 + 6.0 * (i % 40) / 40, "AUT");
            x.vp = 0.0;
            return with(x, MemberSignals.VP_B, 0.0);
        });
        TypeAssessment a = run(split(gap), s);
        assertEquals(1.0, a.atSplitShare, 1e-12);
        for (TypeAssessment.Valve v : a.valves) {
            assertNotEquals(v.valve, "STUCK", v.state);
            assertEquals(v.valve, 0.0, v.activeShare, 1e-12);
        }
        assertNull(a.finding);
        assertTrue("a verified gap corrects a stiction reading (T43)", TypeVerdict.correctedSplitGap(a));
        assertEquals("CORRECTED_SPLIT_GAP", TypeVerdict.CORRECTED_SPLIT_GAP);
    }

    /** T18 / E08: OP 50 commands both valves to 9.0909 %; both valves at that position follow; the regime is OVERLAP. */
    @Test
    public void t18OverlapIsItsOwnRegime() {
        List<CplmNormalizedSample> s = series(N, i -> {
            CplmNormalizedSample x = sample("P1", i, 5, 5, 50, "AUT");
            x.vp = 100.0 * 5 / 55;
            return with(x, MemberSignals.VP_B, 100.0 * 5 / 55);
        });
        TypeAssessment a = run(split(BranchMapTest.E08.replace("}", ",\"vpBranch\":\"A\"}")), s);
        assertEquals(1.0, a.overlapShare, 1e-12);
        assertNull("no single valve holds the window", a.dominantSide);
        assertEquals("VP_FOLLOWS", valve(a, "A").state);
        assertEquals("VP_FOLLOWS", valve(a, "B").state);
        assertEquals("SPLIT_RANGE_BOTH_SIDES", TypeVerdict.blocked(a, RoleApplicability.Check.VALVE_SHAPE));
    }

    /** T19: valve B unavailable - past the transition valve A is full and nothing more is available: capacity limited. */
    @Test
    public void t19ASecondValveUnavailableLimitsCapacityAtTheTransition() {
        String e06b = "{\"aClosedAt\":0,\"aOpenAt\":50,\"bClosedAt\":50,\"bOpenAt\":100,\"splitDeadBand\":0,\"bAvailable\":false,"
                + "\"vpBranch\":\"A\"}";
        List<CplmNormalizedSample> s = series(N, i -> e06(i, i < N / 2 ? 40 : 60));
        TypeAssessment a = run(split(e06b), s);
        assertEquals(0.5, a.capacityLimitedShare, 1e-12);
        assertTrue(a.flags.contains("SPLIT_CAPACITY_LIMITED"));
        assertEquals("UNAVAILABLE", valve(a, "B").state);
        assertEquals(Boolean.FALSE, valve(a, "B").available);
    }

    /** H3 / D06: the controller's VP with no confirmed valve is used for no valve; never stiction from it. */
    @Test
    public void anUnconfirmedVpIsUsedForNoValve() {
        List<CplmNormalizedSample> s = series(N, i -> {
            CplmNormalizedSample x = sample("P1", i, 5, 5, 60 + 30.0 * i / N, "AUT");
            x.vp = 20.0;                                              // frozen: would read STUCK against valve A's demand
            return x;
        });
        TypeAssessment a = run(split(SplitRangeRulesTest.LAB.replace(",\"vpBranch\":\"A\"", "")), s);
        assertNull(a.vpBranch);
        assertEquals("NO_BRANCH_CONFIRMED", valve(a, "A").state);
        assertEquals("NO_BRANCH_CONFIRMED", valve(a, "B").state);
        assertTrue(a.flags.contains("SPLIT_VP_BRANCH_NOT_CONFIRMED"));
        assertNull(a.finding);
    }

    /** T24 / E12: the travel sensor failed (VP BAD) while the demand moves 40 -> 60: a feedback fault, never stiction. */
    @Test
    public void t24AFailedTravelSensorIsAFeedbackFaultNotStiction() {
        List<CplmNormalizedSample> s = series(N, i -> {
            CplmNormalizedSample x = sample("P1", i, 50, 50, 70 + 10.0 * i / N, "AUT");   // valve A demand 40 -> 60
            x.vp = 40.0;
            RoleObservation o = new RoleObservation();
            o.role = "vp";
            o.value = 40.0;
            o.quality = "BAD";
            o.sampleTsMs = x.eventTsMs;
            x.roles.put("vp", o);
            return x;
        });
        TypeAssessment a = run(split(SplitRangeRulesTest.LAB), s);
        TypeAssessment.Valve va = valve(a, "A");
        assertEquals("FEEDBACK_FAULT", va.state);
        assertEquals("POSITION_INVALID", va.feedbackFault);
        assertEquals(1.0, va.feedbackInvalidShare, 1e-12);
        assertNull("no stiction / not-following finding", a.finding);
        assertTrue(a.flags.contains("VALVE_A_FEEDBACK_FAULT"));
        CplmGateResult r = new CplmGateResult();
        r.structure = a;
        r.diagnosis = "NO_CALL";
        TypeAttribution.apply(r);
        assertEquals("NO_CALL", r.diagnosis);
        assertTrue(r.observabilityFlags.contains("POSITION_FEEDBACK_FAULT"));
        assertTrue(r.recommendation, r.recommendation.contains("position feedback of valve A is not valid"));
    }

    /** T24 at fusion: a GOOD-looking frozen position with the positioner known failed is a feedback fault, not STUCK. */
    @Test
    public void t24AFailedPositionerTurnsStuckIntoAFeedbackFault() {
        List<CplmNormalizedSample> s = series(N, i -> {
            CplmNormalizedSample x = sample("P1", i, 50, 50, 70 + 10.0 * i / N, "AUT");
            x.vp = 40.0;
            return x;
        });
        TypeAssessment a = run(split(SplitRangeRulesTest.LAB), s);
        assertEquals("STUCK", valve(a, "A").state);
        PairHealthInput failed = new PairHealthInput() {
            @Override public Validity measurement(String loopId, long start, long end) { return Validity.UNKNOWN; }
            @Override public Validity positioner(String loopId, long start, long end) { return Validity.INVALID; }
        };
        TypeAttribution.applyHealth(a, failed, "P1", START, end(N));
        assertEquals("FEEDBACK_FAULT", valve(a, "A").state);
        assertEquals("POSITIONER_FAILED", valve(a, "A").feedbackFault);
        assertEquals("INVALID", valve(a, "A").positionerHealth);
        assertNull(a.finding);
        assertFalse(a.flags.contains("VALVE_A_STUCK"));
        TypeAttribution.applyHealth(a, PairHealthInput.NONE, "P1", START, end(N));
        assertEquals("UNKNOWN health changes nothing", "FEEDBACK_FAULT", valve(a, "A").state);
    }

    /** M10: three valves, positions for A and B only; C's demanded travel is still counted. */
    @Test
    public void threeValvesAreJudgedEachOnItsOwnCommand() {
        String three = "{\"branches\":[{\"name\":\"A\",\"closedAt\":0,\"openAt\":33},{\"name\":\"B\",\"closedAt\":33,\"openAt\":66},"
                + "{\"name\":\"C\",\"closedAt\":66,\"openAt\":100}],\"splitDeadBand\":0,\"vpBranch\":\"A\"}";
        List<CplmNormalizedSample> s = series(N, i -> sample("P1", i, 5, 5, 70 + 20.0 * i / N, "AUT"));
        TypeAssessment a = run(split(three), s);
        assertEquals(3, a.valves.size());
        assertEquals("C", a.dominantSide);
        assertEquals("NO_VP", valve(a, "C").state);
        assertTrue(valve(a, "C").demandedTravelPp > 50);
    }
}
