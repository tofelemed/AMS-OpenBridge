package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.util.ArrayList;
import java.util.List;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

/**
 * CHG-420 (SME review R02 15.2, E15, D10, acceptance test T34; item M5): the normal-mode KPI is closed-when-required over the
 * required-and-known time, unknown time is shown on its own, nothing known is unavailable (null, never 0 or 100 %), and with
 * no declared duty there is known mode time and residence but no compliance share.
 */
public class NormalModeDutyTest {

    private static List<CplmNormalizedSample> minutes(CplmLoopStructure st, Object... modeAndCount) {
        List<CplmNormalizedSample> out = new ArrayList<>();
        long t = 0;
        for (int k = 0; k < modeAndCount.length; k += 2) {
            for (int i = 0; i < (Integer) modeAndCount[k + 1]; i++, t += 60_000L) {
                CplmNormalizedSample s = new CplmNormalizedSample();
                s.mode = (String) modeAndCount[k];
                s.eventTsMs = t;
                s.loopStructure = st;
                out.add(s);
            }
        }
        return out;
    }

    private static CplmLoopStructure duty(String kind, String... except) {
        CplmLoopStructure st = new CplmLoopStructure();
        st.normalMode = "CAS";
        st.requiredDuty = kind;
        st.dutyExceptModes = except.length == 0 ? null : except;
        return st;
    }

    @Test
    public void t34_e15_approvedStartupThenRequiredCascade() {
        // 20 minutes of approved direct start-up (slave AUT, an approved exception), then 40 minutes of required, closed cascade
        NormalModeDetail d = NormalModeDetail.of(minutes(duty("EXCEPT_MODES", "AUT"), "AUT", 20, "CAS", 40), "CAS", null);
        assertEquals("closed when required = 40 / 40", 1.0, d.requiredPct, 1e-12);
        assertEquals("wall-clock closed fraction, shown separately = 40 / 60", 40.0 / 60.0, d.knownPct, 1e-12);
        assertEquals(0.0, d.requiredUnknownPct, 1e-12);
        assertEquals(1.0 / 3.0, d.residence.get("AUT"), 1e-12);
        assertEquals(2.0 / 3.0, d.residence.get("CAS"), 1e-12);
        assertEquals("EXCEPT_MODES", d.requiredDuty);
        assertEquals("SAMPLES", d.basis);
    }

    @Test
    public void withoutADeclaredDuty_knownTimeAndResidenceButNoCompliance() {
        NormalModeDetail d = NormalModeDetail.of(minutes(duty(null), "AUT", 20, "CAS", 40), "CAS", null);
        assertNull("D10 pending: no compliance verdict", d.requiredPct);
        assertNull(d.requiredUnknownPct);
        assertNull(d.requiredDuty);
        assertEquals(40.0 / 60.0, d.knownPct, 1e-12);
    }

    @Test
    public void unknownTimeIsNeitherOffNormalNorHidden() {
        NormalModeDetail d = NormalModeDetail.of(minutes(duty("ALWAYS"), "UNKNOWN", 10, "CAS", 30, "MAN", 20), "CAS", null);
        assertEquals("closed / required-known = 30 / 50", 0.6, d.requiredPct, 1e-12);
        assertEquals("unknown-required / total-required", 10.0 / 60.0, d.requiredUnknownPct, 1e-12);
        assertEquals(10.0 / 60.0, d.unknownPct, 1e-12);
        assertEquals("of the known time", 30.0 / 50.0, d.knownPct, 1e-12);
        assertEquals(10.0 / 60.0, d.residence.get(NormalModeDetail.UNKNOWN), 1e-12);
        assertEquals("the legacy share helper uses the known time too", 0.6, NormalMode.share(minutes(null, "UNKNOWN", 10, "CAS", 30, "MAN", 20), "CAS"), 1e-12);
    }

    @Test
    public void nothingKnownIsUnavailableNeverZeroOrHundred() {
        NormalModeDetail d = NormalModeDetail.of(minutes(duty("ALWAYS"), "UNKNOWN", 30), "CAS", null);
        assertNull(d.requiredPct);
        assertNull(d.knownPct);
        assertEquals(1.0, d.requiredUnknownPct, 1e-12);
        assertNull(NormalMode.share(new ArrayList<>(), "CAS"));
        assertNull("no normal mode: no detail", NormalModeDetail.of(minutes(null, "CAS", 3), null, null));
        // only approved exceptions: no required time at all, so no compliance share and no unknown-required share
        NormalModeDetail e = NormalModeDetail.of(minutes(duty("EXCEPT_MODES", "AUT"), "AUT", 30), "CAS", null);
        assertNull(e.requiredPct);
        assertNull(e.requiredUnknownPct);
    }

    @Test
    public void timeWeightsReplaceTheSampleCount() {
        // CHG-424: the same minutes, but the AUT sample held 5 times longer
        List<CplmNormalizedSample> s = minutes(duty("ALWAYS"), "AUT", 1, "CAS", 1);
        NormalModeDetail d = NormalModeDetail.of(s, "CAS", new double[]{50, 10});
        assertEquals("TIME", d.basis);
        assertEquals(10.0 / 60.0, d.requiredPct, 1e-12);
    }

    @Test
    public void theDetailRoundTripsThroughJson() throws Exception {
        NormalModeDetail d = NormalModeDetail.of(minutes(duty("ALWAYS"), "UNKNOWN", 10, "CAS", 30, "MAN", 20), "CAS", null);
        ObjectNode o = new ObjectMapper().createObjectNode();
        d.write(o);
        NormalModeDetail back = NormalModeDetail.read(o);
        assertEquals(d.requiredPct, back.requiredPct);
        assertEquals(d.requiredUnknownPct, back.requiredUnknownPct);
        assertEquals(d.knownPct, back.knownPct);
        assertEquals(d.residence, back.residence);
        assertEquals("ALWAYS", back.requiredDuty);
        ObjectNode none = new ObjectMapper().createObjectNode();
        NormalModeDetail.of(minutes(duty(null), "CAS", 2), "CAS", null).write(none);
        assertEquals("absent, never 0", true, none.get("required_pct").isNull());
    }

    @Test
    public void theRegistryDeclaresTheDuty() {
        CplmLoopStructure a = CplmLoopStructureParser.parse("L1",
                "{\"version\":1,\"normalMode\":\"CAS\",\"requiredDuty\":{\"kind\":\"always\"},\"memberships\":[]}", null);
        assertEquals("ALWAYS", a.requiredDuty);
        assertNull(a.dutyExceptModes);
        CplmLoopStructure e = CplmLoopStructureParser.parse("L1",
                "{\"version\":1,\"normalMode\":\"CAS\",\"requiredDuty\":{\"kind\":\"EXCEPT_MODES\",\"exceptModes\":[\"aut\",\"BOGUS\"]},\"memberships\":[]}", null);
        assertEquals("EXCEPT_MODES", e.requiredDuty);
        assertArrayEquals(new String[]{"AUT"}, e.dutyExceptModes);
        CplmLoopStructure bad = CplmLoopStructureParser.parse("L1",
                "{\"version\":1,\"normalMode\":\"CAS\",\"requiredDuty\":{\"kind\":\"SOMETIMES\"},\"memberships\":[]}", null);
        assertNull("an unknown duty is not declared", bad.requiredDuty);
        CplmLoopStructure noExceptions = CplmLoopStructureParser.parse("L1",
                "{\"version\":1,\"normalMode\":\"CAS\",\"requiredDuty\":{\"kind\":\"EXCEPT_MODES\"},\"memberships\":[]}", null);
        assertNull(noExceptions.requiredDuty);
        CplmLoopStructure without = CplmLoopStructureParser.parse("L1", "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[]}", null);
        assertNull("no key: not declared (as before)", without.requiredDuty);
    }
}
