package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.structure.CauseRules.Cause;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.util.Arrays;
import java.util.List;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * SME review R02: H1 (CHG-390, T38) an instrument fault inhibits only the checks that use its signal and the partner's
 * independent finding stays; M3 (CHG-396) candidate causes with their evidence and an explicit unresolved result; H6
 * (CHG-392, T09-T11) a shape alone is a valve suspicion, never the pair valve cause; M2 (CHG-395, T07) not following / at a
 * limit is an observation with candidate explanations.
 */
public class R02CauseHypothesesTest {
    static final String M = CauseRulesTest.M, S = CauseRulesTest.S;

    /** A closed pair with nothing wrong; each test adds its evidence. */
    static PairAssessment quiet() {
        PairAssessment a = new PairAssessment();
        a.masterLoopId = M;
        a.slaveLoopId = S;
        a.closedShare = 0.97;
        a.followState = "FOLLOWS";
        a.slaveVpState = "NO_VP";
        a.slaveCyclesAlone = "FALSE";
        return a;
    }

    static PairAssessment decide(PairAssessment a, boolean shape) {
        CauseRules.decide(a, PairHealthInput.NONE, 0, 1, () -> shape);
        return a;
    }

    static PairHypothesis hyp(PairAssessment a, String cause) {
        return a.hypotheses == null ? null : PairHypothesis.find(Arrays.asList(a.hypotheses), cause);
    }

    static List<String> list(String[] v) {
        return v == null ? Arrays.<String>asList() : Arrays.asList(v);
    }

    @Test
    public void t38_badMasterPvAndAFailingSlaveValveAreTwoIssues() {
        PairAssessment a = quiet();
        a.masterBadShare = 0.6;
        a.slaveVpState = "VP_NOT_FOLLOWING";
        decide(a, false);
        assertEquals(Cause.INSTRUMENT.name(), a.cause);
        assertEquals("the instrument issue is on the master", M, a.causeLoopId);
        assertArrayEquals(new String[]{M}, a.instrumentLoopIds);
        assertEquals("the slave valve finding does not use the master PV: kept", Cause.SLAVE_VALVE.name(), a.independentCause);
        assertEquals(S, a.independentCauseLoopId);
        assertTrue(list(a.inhibitedChecks).containsAll(Arrays.asList("MASTER_CYCLE", "MASTER_SWING", "WHO_LEADS", "SAME_PERIOD")));
        assertFalse("the slave's own checks run", list(a.inhibitedChecks).contains("SLAVE_VP"));
        assertTrue(list(a.observations).contains("UPSTREAM_DEMAND_NOT_VALID"));
        assertEquals(PairHypothesis.SUPPORTED, hyp(a, "SLAVE_VALVE").status);

        // attribution: the master is excluded for its transmitter, the slave gets its own valve finding
        CplmGateResult master = PairAttribution.apply(PairAttributionTest.verdict(M, "DETECTED_OSCILLATION", a));
        assertEquals("EXCLUDED_INSTRUMENT_HEALTH", master.diagnosis);
        CplmGateResult slave = PairAttribution.apply(PairAttributionTest.verdict(S, "NO_CALL", a));
        assertEquals("DETECTED_FINAL_ELEMENT_NONLINEARITY", slave.diagnosis);
        assertTrue(slave.observabilityFlags.containsAll(Arrays.asList("PAIR_PARTNER_INSTRUMENT", "PAIR_UPSTREAM_DEMAND_NOT_VALID",
                "PAIR_INDEPENDENT_ISSUE")));
        // the JSON keeps both
        ObjectNode o = new ObjectMapper().createObjectNode();
        a.write(o);
        PairAssessment back = PairAssessment.read(o);
        assertEquals(Cause.SLAVE_VALVE.name(), back.independentCause);
        assertArrayEquals(a.instrumentLoopIds, back.instrumentLoopIds);
        assertArrayEquals(a.inhibitedChecks, back.inhibitedChecks);
        assertEquals(a.hypotheses.length, back.hypotheses.length);
        assertEquals(a.unresolved, back.unresolved);
    }

    @Test
    public void t38_aBadMasterPvLeavesTheSlavesOwnTrackingReported() {
        PairAssessment a = quiet();
        a.masterBadShare = 0.6;
        a.masterPeriodS = 300;                     // inhibited: uses the master PV
        decide(a, false);
        assertEquals(Cause.INSTRUMENT.name(), a.cause);
        assertNull("nothing independent found", a.independentCause);
        CplmGateResult slave = PairAttribution.apply(PairAttributionTest.verdict(S, "DETECTED_OSCILLATION", a));
        assertEquals("the slave's own finding stays", "DETECTED_OSCILLATION", slave.diagnosis);
        assertTrue(slave.observabilityFlags.contains("PAIR_UPSTREAM_DEMAND_NOT_VALID"));
        CplmGateResult master = PairAttribution.apply(PairAttributionTest.verdict(M, "DETECTED_OSCILLATION", a));
        assertEquals("EXCLUDED_INSTRUMENT_HEALTH", master.diagnosis);
    }

    @Test
    public void aBadSlavePvMakesTheMastersFindingItsSymptom() {
        PairAssessment a = quiet();
        a.slaveBadShare = 0.6;
        a.slaveLimited = true;                     // inhibited: uses the slave PV
        a.masterPeriodS = 300;
        decide(a, false);
        assertEquals(Cause.INSTRUMENT.name(), a.cause);
        assertEquals(S, a.causeLoopId);
        assertTrue(list(a.inhibitedChecks).containsAll(Arrays.asList("SLAVE_LIMIT", "SLAVE_FOLLOW", "SLAVE_SHAPE")));
        assertFalse(list(a.observations).contains("SLAVE_AT_LIMIT"));
        CplmGateResult master = PairAttribution.apply(PairAttributionTest.verdict(M, "DETECTED_OSCILLATION", a));
        assertEquals("EXCLUDED_COUNTED_ON_PARTNER", master.diagnosis);
        CplmGateResult slave = PairAttribution.apply(PairAttributionTest.verdict(S, "DETECTED_OSCILLATION", a));
        assertEquals("EXCLUDED_INSTRUMENT_HEALTH", slave.diagnosis);
    }

    @Test
    public void bothTransmittersFailed_bothAreInstrumentLoops() {
        PairAssessment a = quiet();
        a.masterBadShare = 0.6;
        a.slaveBadShare = 0.7;
        decide(a, false);
        assertEquals(Cause.INSTRUMENT.name(), a.cause);
        assertArrayEquals(new String[]{S, M}, a.instrumentLoopIds);
        for (String loop : new String[]{M, S}) {
            CplmGateResult r = PairAttribution.apply(PairAttributionTest.verdict(loop, "DETECTED_OSCILLATION", a));
            assertEquals(loop, "EXCLUDED_INSTRUMENT_HEALTH", r.diagnosis);
        }
    }

    @Test
    public void applyHealth_aFailedMasterTransmitterKeepsTheSlaveValveFinding() {
        PairAssessment a = quiet();
        a.slaveVpState = "VP_NOT_FOLLOWING";
        decide(a, false);
        assertEquals(Cause.SLAVE_VALVE.name(), a.cause);
        PairHealthInput masterFailed = (loop, s, e) -> M.equals(loop) ? PairHealthInput.Validity.INVALID : PairHealthInput.Validity.VALID;
        assertTrue(CauseRules.applyHealth(a, masterFailed, 0, 1));
        assertEquals(Cause.INSTRUMENT.name(), a.cause);
        assertEquals(M, a.causeLoopId);
        assertEquals("master transmitter failed (device state)", a.causeReason);
        assertEquals(Cause.SLAVE_VALVE.name(), a.independentCause);
        assertFalse("UNKNOWN changes nothing", CauseRules.applyHealth(a, masterFailed, 0, 1));
    }

    @Test
    public void m3_noIdentifiableCauseIsExplicitlyUnresolved() {
        PairAssessment a = quiet();
        a.masterPeriodS = 300;
        a.slavePeriodS = 900;
        decide(a, false);
        assertEquals(Cause.NOT_DECIDED.name(), a.cause);
        assertTrue(a.unresolved);
        assertTrue(a.problemExists);

        PairAssessment ok = decide(quiet(), false);
        assertEquals(Cause.NO_PAIR_PROBLEM.name(), ok.cause);
        assertFalse(ok.unresolved);
        assertEquals(0, ok.hypotheses.length);
    }

    @Test
    public void m3_supportedEvidenceKeepsAPrimaryCauseAndTheOthersStayCandidates() {
        PairAssessment a = quiet();
        a.slaveVpState = "VP_NOT_FOLLOWING";
        a.slaveLimited = true;
        decide(a, false);
        assertEquals(Cause.SLAVE_VALVE.name(), a.cause);
        assertFalse(a.unresolved);
        assertEquals(PairHypothesis.SUPPORTED, hyp(a, "SLAVE_VALVE").status);
        assertTrue("valve evidence merged", list(hyp(a, "SLAVE_VALVE").supporting).containsAll(Arrays.asList("VP_NOT_FOLLOWING", "SLAVE_AT_LIMIT")));
        assertEquals(PairHypothesis.CANDIDATE, hyp(a, "SUPPLY_OR_CAPACITY").status);
        assertEquals(PairHypothesis.CANDIDATE, hyp(a, "UPSTREAM_DEMAND").status);
    }

    @Test
    public void t09_t11_aShapeAloneIsAValveSuspicionNotTheValveCause() {
        PairAssessment a = quiet();
        a.masterPeriodS = 300;
        a.slavePeriodS = 900;
        decide(a, true);
        assertNotEquals(Cause.SLAVE_VALVE.name(), a.cause);
        assertEquals("SHAPE_FOUND", a.slaveShapeState);
        assertEquals(PairHypothesis.CANDIDATE, hyp(a, "SLAVE_VALVE").status);
        assertTrue(list(hyp(a, "SLAVE_VALVE").contradicting).contains("NO_VALID_VP"));
        assertTrue(list(a.observations).contains("VALVE_SUSPECTED"));
        assertTrue(a.unresolved);

        // stiction-qualified multi-evidence names the valve
        PairAssessment q = quiet();
        q.masterPeriodS = 300;
        q.slavePeriodS = 900;
        CauseRules.decide(q, PairHealthInput.NONE, 0, 1, () -> {
            q.slaveShapeState = "STICTION_QUALIFIED";
            return true;
        });
        assertEquals(Cause.SLAVE_VALVE.name(), q.cause);
        assertEquals(PairHypothesis.SUPPORTED, hyp(q, "SLAVE_VALVE").status);

        // valid valve-position evidence names the valve with no shape at all
        PairAssessment vp = quiet();
        vp.slaveVpState = "VP_NOT_FOLLOWING";
        assertEquals(Cause.SLAVE_VALVE.name(), decide(vp, false).cause);
    }

    @Test
    public void t07_notFollowingIsAnObservationWithCandidateExplanations() {
        PairAssessment a = quiet();
        a.followState = "NOT_FOLLOWING";
        decide(a, false);
        assertEquals("compatible code, now an observation", Cause.SLAVE_LIMITED_OR_NOT_FOLLOWING.name(), a.cause);
        assertTrue(a.unresolved);
        assertTrue(a.causeReason.contains("an observation"));
        assertTrue(list(a.observations).contains("SLAVE_NOT_FOLLOWING"));
        for (String c : new String[]{"SUPPLY_OR_CAPACITY", "UPSTREAM_DEMAND", "SLAVE_VALVE", "SLAVE_TUNING"}) {
            assertNotNull(c, hyp(a, c));
            assertEquals(c, PairHypothesis.CANDIDATE, hyp(a, c).status);
        }
        assertEquals("SLAVE_AT_LIMIT_OR_NOT_FOLLOWING", PairAttribution.label(Cause.SLAVE_LIMITED_OR_NOT_FOLLOWING));
    }

    @Test
    public void aRecordBeforeR02StillReadsAndAttributes() {
        PairAssessment old = PairAttributionTest.pair(Cause.INSTRUMENT);
        assertNull(old.instrumentLoopIds);
        CplmGateResult s = PairAttribution.apply(PairAttributionTest.verdict(S, "DETECTED_OSCILLATION", old));
        assertEquals("the counted loop is the failed one", "EXCLUDED_INSTRUMENT_HEALTH", s.diagnosis);
        ObjectNode o = new ObjectMapper().createObjectNode();
        PairAssessment fresh = quiet();
        fresh.write(o);
        assertFalse("no new keys without findings", o.has("hypotheses") || o.has("speed_estimation_method"));
        PairAssessment back = PairAssessment.read(o);
        assertNull(back.hypotheses);
        assertFalse(back.unresolved);
    }
}
