package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.structure.CauseRules.Cause;
import org.junit.Test;

import java.util.Arrays;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;

/**
 * CHG-270: one problem per pair. For every cause and every pair of own diagnoses, exactly one of the two loops counts the
 * pair's problem (a banded finding), and no affected loop counts it again.
 */
public class PairAttributionTest {
    static final String M = CauseRulesTest.M, S = CauseRulesTest.S;
    static final List<String> OWN = Arrays.asList("NO_CALL", "INSUFFICIENT_EVIDENCE", "DETECTED_OSCILLATION",
            "SUSPECTED_STICTION", "CONFIRMED_STICTION", "CLASSIFIED_OSCILLATION", "EXCLUDED_MODE", "EXCLUDED_DATA_QUALITY");

    static PairAssessment pair(Cause cause) {
        PairAssessment p = new PairAssessment();
        p.masterLoopId = M;
        p.slaveLoopId = S;
        p.cause = cause.name();
        p.problemExists = true;
        p.causeReason = "reason";
        switch (cause) {
            case INSTRUMENT:
            case SLAVE_VALVE:
            case SLAVE_CYCLES:
            case SLAVE_LIMITED_OR_NOT_FOLLOWING:
                p.countedOnLoopId = S;
                p.affectedLoopId = M;
                break;
            case NOT_DECIDED:
                p.countedOnLoopId = S;
                p.affectedLoopId = M;
                break;
            default:
                p.countedOnLoopId = M;
                p.affectedLoopId = S;
        }
        return p;
    }

    static CplmGateResult verdict(String loop, String diagnosis, PairAssessment p) {
        CplmGateResult r = new CplmGateResult();
        r.loopId = loop;
        r.diagnosis = diagnosis;
        r.gate15Status = diagnosis.startsWith("EXCLUDED") ? "INSUFFICIENT_EVIDENCE" : "DETECTED";
        r.cascade = p;
        return r;
    }

    static boolean counts(CplmGateResult r) {
        return r.diagnosis.matches("^(DETECTED|CLASSIFIED|SUSPECTED|CONFIRMED)_.*");
    }

    @Test
    public void exactlyOneLoopCountsThePairProblem() {
        int cases = 0;
        for (Cause c : Cause.values()) {
            if (c == Cause.NO_PAIR_PROBLEM || c == Cause.CASCADE_NOT_CLOSED) continue;
            for (String dm : OWN) {
                for (String ds : OWN) {
                    PairAssessment pm = pair(c), ps = pair(c);
                    CplmGateResult m = PairAttribution.apply(verdict(M, dm, pm));
                    CplmGateResult s = PairAttribution.apply(verdict(S, ds, ps));
                    CplmGateResult counted = M.equals(pm.countedOnLoopId) ? m : s;
                    CplmGateResult affected = counted == m ? s : m;
                    String label = c + " " + dm + " / " + ds;
                    assertTrue(label + " affected never counts: " + affected.diagnosis, !counts(affected));
                    if (c == Cause.INSTRUMENT) {
                        assertTrue(label, !counts(counted));
                    } else {
                        String before = counted == m ? dm : ds;
                        boolean excludedBefore = before.startsWith("EXCLUDED");
                        assertEquals(label + " counted once: " + counted.diagnosis, !excludedBefore, counts(counted));
                    }
                    cases++;
                }
            }
        }
        assertEquals(7 * 8 * 8, cases);
    }

    @Test
    public void theAffectedLoopKeepsItsOwnDiagnosisInThePair() {
        PairAssessment p = pair(Cause.SLAVE_VALVE);
        CplmGateResult m = PairAttribution.apply(verdict(M, "SUSPECTED_OSCILLATION", p));
        assertEquals("EXCLUDED_COUNTED_ON_PARTNER", m.diagnosis);
        assertEquals("SUSPECTED_OSCILLATION", p.ownDiagnosis);
        assertEquals("NOT_APPLICABLE", m.gate15Status);
        assertTrue(m.observabilityFlags.contains("PAIR_AFFECTED"));
    }

    @Test
    public void aClearCountedLoopGetsThePairFindingAtTheLowestBand() {
        PairAssessment p = pair(Cause.TOO_CLOSE_IN_SPEED);
        CplmGateResult m = PairAttribution.apply(verdict(M, "NO_CALL", p));
        assertEquals("DETECTED_CASCADE_SPEED_RATIO", m.diagnosis);
        assertEquals("LOW", m.severity);
        assertEquals(0.35, m.confidence, 1e-12);
        assertEquals("NO_CALL", p.ownDiagnosis);

        CplmGateResult atLimit = verdict(S, "INSUFFICIENT_EVIDENCE", pair(Cause.SLAVE_CYCLES));
        atLimit.observabilityFlags.add("AT_LIMIT");
        assertEquals("CHG-457: at its limit an oscillation is not judged, also not from the pair",
                "INSUFFICIENT_EVIDENCE", PairAttribution.apply(atLimit).diagnosis);

        CplmGateResult kept = PairAttribution.apply(verdict(M, "CONFIRMED_STICTION", pair(Cause.TOO_CLOSE_IN_SPEED)));
        assertEquals("its own banded finding stays", "CONFIRMED_STICTION", kept.diagnosis);
        assertNull(kept.cascade.ownDiagnosis);

        assertEquals("FINAL_ELEMENT_NONLINEARITY", PairAttribution.label(Cause.SLAVE_VALVE));
        assertEquals("R02 M2: an observation, not a named capacity cause", "SLAVE_AT_LIMIT_OR_NOT_FOLLOWING",
                PairAttribution.label(Cause.SLAVE_LIMITED_OR_NOT_FOLLOWING));
        assertEquals("PAIR_PROBLEM", PairAttribution.label(Cause.NOT_DECIDED));
    }

    @Test
    public void anInstrumentCauseMakesNoControlClaim() {
        CplmGateResult s = PairAttribution.apply(verdict(S, "SUSPECTED_STICTION", pair(Cause.INSTRUMENT)));
        assertEquals("EXCLUDED_INSTRUMENT_HEALTH", s.diagnosis);
        assertEquals(0.0, s.confidence, 0.0);
    }

    @Test
    public void nothingChangesWithoutAPairProblem() {
        for (Cause c : new Cause[]{Cause.NO_PAIR_PROBLEM, Cause.CASCADE_NOT_CLOSED}) {
            PairAssessment p = pair(c);
            p.problemExists = false;
            p.countedOnLoopId = null;
            for (String d : OWN) {
                CplmGateResult r = verdict(M, d, p);
                String g15 = r.gate15Status;
                assertSame(r, PairAttribution.apply(r));
                assertEquals(d, r.diagnosis);
                assertEquals(g15, r.gate15Status);
                assertTrue(r.observabilityFlags.isEmpty());
            }
        }
        CplmGateResult standalone = verdict(M, "SUSPECTED_STICTION", null);
        assertSame(standalone, PairAttribution.apply(standalone));
        assertEquals("SUSPECTED_STICTION", standalone.diagnosis);
        assertNull(PairAttribution.apply(null));
    }
}
