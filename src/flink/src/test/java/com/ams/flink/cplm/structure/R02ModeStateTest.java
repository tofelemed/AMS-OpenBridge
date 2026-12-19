package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.ModeVocabulary;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * SME review R02 H5 (CHG-391, section 4, T01-T03, T47): a slave in RCAS takes its set point from a computer, not the local
 * master - its own state, no closed-pair claim; no mode is guessed from a substring (an unmapped value is UNKNOWN with a
 * reason, the raw value kept); nothing the gateway does not send is inferred from its four codes.
 */
public class R02ModeStateTest {

    @Test
    public void t01_aSlaveInRcasIsSupervisoryNotAClosedCascade() {
        for (String master : new String[]{"AUT", "CAS", "MAN"}) {
            CascadeState s = CascadeState.of("RCAS", master);
            assertEquals(master, CascadeState.SUPERVISORY_SP, s);
            assertFalse("no closed-pair claim", s == CascadeState.CLOSED);
            assertFalse("the master does not drive the slave", s.masterJudged);
            assertTrue("the slave still controls its own variable", s.slaveJudged);
        }
        assertEquals(CascadeState.CLOSED, CascadeState.of("CAS", "AUT"));
    }

    @Test
    public void t03_noSubstringClassification() {
        for (String v : new String[]{"AUTOCAS", "AUTOMODE", "CASCADING", "XCAS", "MANUALLY"}) {
            assertNull(v, CompoundMode.actual(v));
            assertEquals(v, CompoundMode.MODE_NOT_IN_VOCABULARY, CompoundMode.unknownReason(v));
            assertEquals(v, CascadeState.UNKNOWN, CascadeState.of(v, "AUT"));
        }
        assertEquals(CompoundMode.MODE_MISSING, CompoundMode.unknownReason(null));
        assertEquals(CompoundMode.MODE_MISSING, CompoundMode.unknownReason(" "));
        assertEquals(CompoundMode.MODE_MISSING, CompoundMode.unknownReason("UNKNOWN"));
        assertNull("a recognised value has no reason", CompoundMode.unknownReason("CAS"));
        // compound values made of exact words still resolve (precedence unchanged, L1 pending)
        assertEquals(CompoundMode.Word.MAN, CompoundMode.actual("MAN CAS"));
        assertEquals(CompoundMode.Word.OS, CompoundMode.actual("O/S"));
        assertEquals(CompoundMode.Word.IMAN, CompoundMode.actual("IMAN|CAS"));
        assertEquals("the exact lookup has no fallback", null, ModeVocabulary.classifyExact("AUTOCAS"));
    }

    @Test
    public void t47_theFourGatewayCodesNeverMakeStatesTheGatewayDoesNotSend() {
        List<String> codes = Arrays.asList("AUT", "MAN", "CAS", "IMAN");
        for (String s : codes) {
            for (String m : codes) {
                CascadeState st = CascadeState.of(s, m);
                assertNotEquals(s + "/" + m, CascadeState.SUPERVISORY_SP, st);
                assertNotEquals(s + "/" + m, CascadeState.PRIMARY_DIRECT, st);
            }
        }
        // the numeric codes themselves are not words: unmapped, never mapped by position
        for (String n : new String[]{"1", "2", "3", "4"}) {
            assertNull(n, CompoundMode.actual(n));
            assertEquals(CompoundMode.MODE_NOT_IN_VOCABULARY, CompoundMode.unknownReason(n));
        }
    }

    @Test
    public void t02_thePairReportsSupervisoryTimeAndTheUnmappedRawValues() {
        long t0 = PairEvaluatorTest.T0;
        List<CplmNormalizedSample> slave = new ArrayList<>(), master = new ArrayList<>();
        for (int k = 0; k < 100; k++) {
            String sm = k < 50 ? "RCAS" : k < 80 ? "CAS" : "AUTOCAS";
            slave.add(PairEvaluatorTest.sample(PairEvaluatorTest.S, t0 + k * 5000L, sm, 100, 100, 40, 20));
            master.add(PairEvaluatorTest.sample(PairEvaluatorTest.M, t0 + k * 5000L, k == 99 ? "7" : "AUT", 100, 100, 50, 600));
        }
        PairTimeline t = PairTimeline.of(slave, master, t0, t0 + 500_000L, 200);
        assertEquals(0.5, t.share(CascadeState.SUPERVISORY_SP), 1e-9);
        assertEquals(0.3, t.share(CascadeState.CLOSED), 1e-9);
        assertEquals(0.2, t.share(CascadeState.UNKNOWN), 1e-9);
        assertEquals("raw values kept as reported", Arrays.asList("AUTOCAS", "7"), t.unmappedModes);
        assertEquals("the sample keeps its raw base code", "AUTOCAS", slave.get(99).mode);
    }
}
