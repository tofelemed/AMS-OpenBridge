package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.junit.Test;

import java.util.Collections;
import java.util.List;
import java.util.Map;

import static com.ams.flink.cplm.structure.Phase5Samples.*;
import static org.junit.Assert.*;

/**
 * CHG-361 (loop types Phase 5, item 5.3): per-valve checks; the split point is not a limit. Split points as on the lab
 * plant (LT_PIC30320): valve A (gas in) closed at 50 % output, fully open at 100 %; valve B (vent) closed at 50 %, fully
 * open at 0 %.
 */
public class SplitRangeRulesTest {
    private static final int N = 240;
    // R02 D06 (CHG-401): the controller's own VP counts for valve A only once vpBranch says so (lab: it measures valve A)
    static final String LAB = "{\"aClosedAt\":50,\"aOpenAt\":100,\"bClosedAt\":50,\"bOpenAt\":0,\"splitDeadBand\":2,\"vpBranch\":\"A\"}";

    private static CplmLoopStructure split(String settings, String partners) {
        return structure("P1", "SPLIT_RANGE", "MASTER", partners, settings);
    }

    private static TypeAssessment run(CplmLoopStructure st, List<CplmNormalizedSample> s, Map<String, List<CplmNormalizedSample>> peers) {
        return TypeEvaluator.evaluate("P1", st, s, peers, START, end(N), null);
    }

    private static TypeAssessment.Valve valve(TypeAssessment a, String v) {
        for (TypeAssessment.Valve x : a.valves) if (v.equals(x.valve)) return x;
        throw new AssertionError(v);
    }

    /** The controller sample with both valve positions exactly at their demand (vp = A, vp_b = B). */
    private static CplmNormalizedSample at(int i, double op) {
        CplmNormalizedSample s = sample("P1", i, 5, 5, op, "AUT");
        s.vp = Math.max(0, Math.min(100, (op - 50) * 2));
        return with(s, MemberSignals.VP_B, Math.max(0, Math.min(100, (50 - op) * 2)));
    }

    @Test
    public void theSidesOfTheOutput() {
        CplmLoopStructure.Membership m = split(LAB, null).memberships[0];
        assertEquals("A", SplitRangeRules.side(m, 70));
        assertEquals("B", SplitRangeRules.side(m, 30));
        assertNull("inside the dead band", SplitRangeRules.side(m, 51));
        assertNull("no split points", SplitRangeRules.side(split(null, null).memberships[0], 70));
    }

    @Test
    public void anOutputAtTheSplitPointIsNotAtALimit() {
        List<CplmNormalizedSample> s = series(N, i -> at(i, 50 + (i % 3) - 1));
        TypeAssessment a = run(split(LAB, null), s, Collections.emptyMap());
        assertEquals(1.0, a.atSplitShare, 1e-12);
        for (TypeAssessment.Valve v : a.valves) {
            assertEquals(v.valve, 0.0, v.saturatedShare, 1e-12);          // shut at the split point: never "at a limit"
            assertEquals(v.valve, "NOT_RESOLVABLE", v.state);
        }
        assertNull(a.finding);
        assertNull(a.dominantSide);
        assertEquals("SPLIT_RANGE_BOTH_SIDES", TypeVerdict.blocked(a, RoleApplicability.Check.VALVE_SHAPE));
    }

    @Test
    public void aStuckValveBIsNamedAndValveAIsNotBlamed() {
        // venting: the output falls from 40 % to 10 % (valve B demand 20 -> 80 %) but valve B stays at 20 %
        List<CplmNormalizedSample> s = series(N, i -> {
            CplmNormalizedSample x = at(i, 40 - 30.0 * i / N);
            return with(x, MemberSignals.VP_B, 20.0);
        });
        TypeAssessment a = run(split(LAB, null), s, Collections.emptyMap());
        assertEquals("B", a.dominantSide);
        assertEquals("STUCK", valve(a, "B").state);
        assertEquals("VP_B", valve(a, "B").positionSource);
        assertEquals(0.0, valve(a, "A").activeShare, 1e-12);
        assertEquals("valve A is shut because the output is on B's side", 1.0, valve(a, "A").closedByOtherSideShare, 1e-12);
        assertEquals(0.0, valve(a, "A").saturatedShare, 1e-12);
        assertEquals("FINAL_ELEMENT_NONLINEARITY", a.finding);
        assertEquals("B", a.findingValve);
        assertTrue(a.flags.contains("VALVE_B_STUCK"));
    }

    @Test
    public void healthyValvesOnSideAGiveNoFinding() {
        List<CplmNormalizedSample> s = series(N, i -> at(i, 60 + 30.0 * i / N));
        TypeAssessment a = run(split(LAB, null), s, Collections.emptyMap());
        assertEquals("A", a.dominantSide);
        assertEquals("VP_FOLLOWS", valve(a, "A").state);
        assertEquals("OWN_VP", valve(a, "A").positionSource);
        assertNull(a.finding);
        assertNull(TypeVerdict.blocked(a, RoleApplicability.Check.VALVE_SHAPE));
    }

    @Test
    public void valveLoopsGiveThePositionsAndCrossingsAreFlagged() {
        // the output swings across the split point every 2 min; positions from the VALVE_A / VALVE_B member loops
        List<CplmNormalizedSample> s = series(N, i -> sample("P1", i, 5, 5, (i / 12) % 2 == 0 ? 70 : 30, "AUT"));
        List<CplmNormalizedSample> va = series(N, i -> sample("VA", i, (i / 12) % 2 == 0 ? 40 : 0, 0, 0, "CAS"));
        List<CplmNormalizedSample> vb = series(N, i -> sample("VB", i, (i / 12) % 2 == 0 ? 0 : 40, 0, 0, "CAS"));
        Map<String, List<CplmNormalizedSample>> peers = new java.util.HashMap<>();
        peers.put("VA", va);
        peers.put("VB", vb);
        TypeAssessment a = run(split(LAB, partner("VA", "VALVE_A") + "," + partner("VB", "VALVE_B")), s, peers);
        assertEquals("MEMBER_LOOP", valve(a, "A").positionSource);
        assertEquals("VA", valve(a, "A").memberLoopId);
        assertEquals("VP_FOLLOWS", valve(a, "B").state);
        assertTrue(a.crossingsPerHour >= TypeDefaults.SPLIT_CROSSINGS_PER_HOUR_FLAG);
        assertTrue(a.flags.contains("SPLIT_POINT_CYCLING"));
        assertNull(a.dominantSide);
        assertEquals(java.util.Arrays.asList("VA", "VB"), TypeEvaluator.wantedPartners(split(LAB,
                partner("VA", "VALVE_A") + "," + partner("VB", "VALVE_B"))));
    }

    @Test
    public void withoutSplitPointsNothingIsJudged() {
        TypeAssessment a = run(split(null, null), series(N, i -> at(i, 70)), Collections.emptyMap());
        assertEquals("NOT_CONFIGURED", a.signalState);
        assertEquals("SPLIT_POINTS_MISSING", a.reason);
        assertFalse(TypeVerdict.active(a));
    }
}
