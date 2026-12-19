package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.structure.CompoundMode.Word;
import org.junit.Test;

import java.util.Arrays;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/** CHG-264: the cascade state for every slave x master mode combination, compound modes and unknown included. */
public class CascadeStateTest {

    /** Every CENTUM mode as the gateway writes it, plus the "no mode" values. */
    static final List<String> MODES = Arrays.asList("O/S", "IMAN", "TRK", "MAN", "AUT", "CAS", "PRD", "RCAS", "ROUT");
    static final List<String> NO_MODE = Arrays.asList(null, "", "UNKNOWN", "BOGUS", "  ");

    /** The owner's table (loop-types-centum-mode-logic.md section 3), written out independently of the code. */
    static CascadeState expected(String slave, String master) {
        switch (slave) {
            case "RCAS": return CascadeState.SUPERVISORY_SP;          // R02 H5: SP from a computer, not the local master
            case "CAS":
                if (master == null) return CascadeState.UNKNOWN;
                switch (master) {
                    case "AUT": case "CAS": case "RCAS": return CascadeState.CLOSED;
                    case "MAN": case "ROUT": return CascadeState.MASTER_MANUAL;
                    default: return CascadeState.MASTER_NOT_CONTROLLING;
                }
            case "AUT": return CascadeState.OPEN;
            case "MAN":
            case "ROUT": return CascadeState.OPEN_SLAVE_MANUAL;
            case "PRD": return CascadeState.PRIMARY_DIRECT;
            default: return CascadeState.SLAVE_NOT_CONTROLLING;     // O/S, IMAN, TRK
        }
    }

    @Test
    public void everyPlainCombination() {
        int n = 0;
        for (String s : MODES) {
            for (String m : MODES) {
                assertEquals(s + " / " + m, expected(s, m), CascadeState.of(s, m));
                n++;
            }
            for (String m : NO_MODE) {
                assertEquals(s + " / [" + m + "]", expected(s, null), CascadeState.of(s, m));
                n++;
            }
        }
        assertEquals(9 * 14, n);
    }

    @Test
    public void anUnknownSlaveModeIsNeverAPairClaim() {
        for (String s : NO_MODE) {
            for (String m : MODES) assertEquals("[" + s + "] / " + m, CascadeState.UNKNOWN, CascadeState.of(s, m));
        }
        assertEquals("SUP is not a CENTUM block mode", CascadeState.UNKNOWN, CascadeState.of("SUP", "AUT"));
        assertEquals(CascadeState.CLOSED, CascadeState.of("CAS", "SUP"));
    }

    @Test
    public void compoundModesTakeTheWordOfHighestPrecedence() {
        Map<String, Word> c = new LinkedHashMap<>();
        c.put("IMAN (AUT)", Word.IMAN);
        c.put("AUT IMAN", Word.IMAN);
        c.put("O/S MAN", Word.OS);
        c.put("O/S", Word.OS);
        c.put("MAN/O/S", Word.OS);
        c.put("TRK CAS", Word.TRK);
        c.put("CAS MAN", Word.MAN);
        c.put("AUT CAS", Word.AUT);
        c.put("CAS PRD", Word.CAS);
        c.put("PRD RCAS", Word.PRD);
        c.put("RCAS ROUT", Word.RCAS);
        c.put("ROUT", Word.ROUT);
        c.put("cas", Word.CAS);
        c.put("IMAN(CAS)", Word.IMAN);
        c.put("MAN,AUT", Word.MAN);
        for (Map.Entry<String, Word> e : c.entrySet()) assertEquals(e.getKey(), e.getValue(), CompoundMode.actual(e.getKey()));
        // the full precedence: each word beats every word after it
        Word[] order = Word.values();
        for (int i = 0; i < 9; i++) {
            for (int j = i + 1; j < 9; j++) {
                String a = text(order[i]), b = text(order[j]);
                assertEquals(a + " " + b, order[i], CompoundMode.actual(b + " " + a));
                assertEquals(a + " " + b, order[i], CompoundMode.actual(a + " " + b));
            }
        }
        // a compound slave mode decides the state by its actual word
        assertEquals(CascadeState.SLAVE_NOT_CONTROLLING, CascadeState.of("IMAN (CAS)", "AUT"));
        assertEquals(CascadeState.CLOSED, CascadeState.of("CAS", "AUT CAS"));
        assertEquals(CascadeState.MASTER_NOT_CONTROLLING, CascadeState.of("CAS", "IMAN (AUT)"));
        assertEquals(CascadeState.OPEN_SLAVE_MANUAL, CascadeState.of("MAN (CAS)", "IMAN"));
    }

    @Test
    public void unknownWordsNeverGuess() {
        for (String m : NO_MODE) assertNull("[" + m + "]", CompoundMode.actual(m));
        assertNull(CompoundMode.actual("XYZ QQQ"));
        assertEquals("vocabulary synonyms map to their CENTUM word", Word.AUT, CompoundMode.actual("AUTO"));
        assertEquals(Word.MAN, CompoundMode.actual("MANUAL"));
    }

    @Test
    public void whoIsJudgedInEachState() {
        assertTrue(CascadeState.CLOSED.masterJudged && CascadeState.CLOSED.slaveJudged);
        assertFalse(CascadeState.OPEN.masterJudged);
        assertTrue(CascadeState.OPEN.slaveJudged);
        assertEquals(CascadeState.Exclusion.WAITING_FOR_SLAVE, CascadeState.OPEN.masterExclusion);
        assertEquals(CascadeState.Exclusion.WAITING_FOR_SLAVE, CascadeState.OPEN_SLAVE_MANUAL.masterExclusion);
        assertNull("the slave's own MAN is the ordinary G1 exclusion", CascadeState.OPEN_SLAVE_MANUAL.slaveExclusion);
        assertTrue(CascadeState.PRIMARY_DIRECT.masterJudged);
        assertEquals(CascadeState.Exclusion.BYPASSED, CascadeState.PRIMARY_DIRECT.slaveExclusion);
        assertEquals(CascadeState.Exclusion.NOT_CONTROLLING, CascadeState.SLAVE_NOT_CONTROLLING.slaveExclusion);
        assertEquals(CascadeState.Exclusion.NOT_CONTROLLING, CascadeState.MASTER_NOT_CONTROLLING.masterExclusion);
        assertNull("master in MAN: its own G1", CascadeState.MASTER_MANUAL.masterExclusion);
        assertTrue("unknown judges both on their own", CascadeState.UNKNOWN.masterJudged && CascadeState.UNKNOWN.slaveJudged);
    }

    @Test
    public void unexpectedMasterModeIsOnlyASlaveOutOfCasWithAControllingMaster() {
        assertTrue(CascadeState.unexpectedMasterMode("AUT", "AUT"));
        assertTrue(CascadeState.unexpectedMasterMode("MAN", "CAS"));
        assertFalse("CENTUM's own IMAN", CascadeState.unexpectedMasterMode("AUT", "IMAN"));
        assertFalse(CascadeState.unexpectedMasterMode("CAS", "AUT"));
        assertFalse(CascadeState.unexpectedMasterMode(null, "AUT"));
    }

    private static String text(Word w) {
        return w == Word.OS ? "O/S" : w.name();
    }
}
