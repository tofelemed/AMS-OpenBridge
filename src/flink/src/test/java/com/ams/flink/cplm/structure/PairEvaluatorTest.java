package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Random;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-264 / CHG-267 / CHG-268: a cascade window from both loops' samples - states, shares, the masks, the pair measures -
 * is the same seen from the master and from the slave, and each loop's own exclusion follows the SME table.
 */
public class PairEvaluatorTest {
    static final String M = "TIC10403", S = "FIC10401";
    static final long T0 = Instant.parse("2026-12-18T00:00:00Z").toEpochMilli();
    static final long GRID = 5_000L;
    static final long END = T0 + 4 * 3_600_000L;
    static final String SLAVE = "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"SLAVE\",\"outputDrives\":\"VALVE\",\"partners\":[{\"loopId\":\"" + M + "\",\"role\":\"MASTER\"}]}]}";
    static final String MASTER = "{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"MASTER\",\"outputDrives\":\"SLAVE_SP\",\"partners\":[{\"loopId\":\"" + S + "\",\"role\":\"SLAVE\"}]}]}";

    /** Modes over the window: the slave's and the master's mode at sample index i (n samples). */
    interface Modes {
        String[] at(int i, int n);
    }

    static CplmLoopStructure structure(String loop, String json) {
        CplmLoopStructure s = CplmLoopStructureParser.parse(loop, json, null);
        CplmLoopStructure.Membership m = s.memberships[0];
        m.slaveSpLow = 0.0;
        m.slaveSpHigh = 200.0;
        m.masterOpLow = 0.0;
        m.masterOpHigh = 100.0;
        m.slaveOpLow = 0.0;
        m.slaveOpHigh = 100.0;
        return s;
    }

    static CplmNormalizedSample sample(String loop, long ts, String mode, double sp, double pv, double op, double i) {
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = loop;
        s.eventTsMs = ts;
        s.mode = mode;
        s.sp = sp;
        s.pv = pv;
        s.op = op;
        s.i = i;
        s.quality = "GOOD";
        s.loopType = loop.startsWith("F") ? "FIC" : "TIC";
        s.site = "hdpe";
        s.gridSeconds = (int) (GRID / 1000);
        return s;
    }

    /** A pair window: the master's output is the slave SP (scaled 0-100 % -> 0-200), small noise, no cycling. */
    static List<List<CplmNormalizedSample>> pair(Modes modes, double masterErrorWhenOpen) {
        Random r = new Random(7);
        List<CplmNormalizedSample> master = new ArrayList<>(), slave = new ArrayList<>();
        int n = (int) ((END - T0) / GRID);
        for (int k = 0; k < n; k++) {
            long ts = T0 + k * GRID;
            String[] md = modes.at(k, n);
            boolean closed = CascadeState.of(md[0], md[1]) == CascadeState.CLOSED;
            double mop = 50 + r.nextGaussian() * 0.01;
            double mpv = 100 + r.nextGaussian() * 0.05 + (closed ? 0 : masterErrorWhenOpen);
            master.add(sample(M, ts, md[1], 100, mpv, mop, 600));
            double ssp = mop * 2.0;
            slave.add(sample(S, ts, md[0], ssp, ssp + r.nextGaussian() * 0.05, 40 + r.nextGaussian() * 0.05, 20));
        }
        List<List<CplmNormalizedSample>> out = new ArrayList<>();
        out.add(master);
        out.add(slave);
        return out;
    }

    static PairAssessment side(String loop, List<List<CplmNormalizedSample>> p) {
        boolean master = M.equals(loop);
        List<CplmNormalizedSample> own = p.get(master ? 0 : 1);
        Map<String, List<CplmNormalizedSample>> peers = new HashMap<>();
        peers.put(master ? S : M, p.get(master ? 1 : 0));
        return PairEvaluator.evaluate(loop, structure(loop, master ? MASTER : SLAVE), own, peers, T0, END, "4h", null,
                PairHealthInput.NONE);
    }

    /** The pair part of an assessment (everything but this loop's own view). */
    static String pairJson(PairAssessment a) {
        ObjectNode o = new ObjectMapper().createObjectNode();
        a.write(o);
        for (String own : new String[]{"role", "partner_loop_id", "own_judged_share", "own_exclusion", "own_masked_samples",
                "own_masked_good_error_pct", "own_masked_mae", "own_diagnosis"}) o.remove(own);
        return o.toString();
    }

    @Test
    public void aHealthyClosedCascadeIsTheSameFromBothSides() {
        List<List<CplmNormalizedSample>> p = pair((i, n) -> new String[]{"CAS", "AUT"}, 0);
        PairAssessment m = side(M, p), s = side(S, p);
        assertEquals("one pair, one answer", pairJson(m), pairJson(s));
        assertEquals(1.0, m.closedShare, 1e-9);
        assertEquals("CLOSED", m.dominantState);
        assertEquals("OK", m.linkState);
        assertEquals("FOLLOWS", m.followState);
        assertEquals(30.0, m.speedRatio, 1e-9);
        assertEquals("GOOD", m.speedRatioState);
        assertTrue(!m.slaveLimited);
        assertEquals("NO_PAIR_PROBLEM", m.cause);
        assertNull(m.countedOnLoopId);
        assertNull(m.ownExclusion);
        assertNull(s.ownExclusion);
        assertEquals("MASTER", m.role);
        assertEquals(S, m.partnerLoopId);
        assertTrue("almost all instants quiet (constant SP)", m.spQuietShare > 0.9);
        assertEquals("CHG-274: closed throughout, so the slave valve is judged on all of it", 1.0, m.slaveValveMaskShare, 1e-9);
        assertEquals("CHG-275: no master swing", 0.0, m.slaveLimitedSwingShare, 1e-9);
        assertEquals(p.get(0).size(), m.ownMaskedSamples);
        assertEquals(0, s.ownMaskedSamples);
    }

    @Test
    public void aMasterWaitingForItsSlaveIsExcludedNotManual() {
        // the slave in AUT for 80 % of the window: CENTUM puts the master in IMAN
        List<List<CplmNormalizedSample>> p = pair((i, n) -> i < n * 0.8 ? new String[]{"AUT", "IMAN"} : new String[]{"CAS", "AUT"}, 0);
        PairAssessment m = side(M, p), s = side(S, p);
        assertEquals(pairJson(m), pairJson(s));
        assertEquals(0.8, m.openShare, 1e-3);
        assertEquals("WAITING_FOR_SLAVE", m.ownExclusion);
        assertNull("the slave is judged", s.ownExclusion);
        assertEquals("CASCADE_NOT_CLOSED", m.cause);
        assertEquals(0.0, m.unexpectedMasterModeShare, 0.0);

        // the same with the master still reporting AUT: a note for the link or the mode signal
        PairAssessment u = side(M, pair((i, n) -> i < n * 0.8 ? new String[]{"AUT", "AUT"} : new String[]{"CAS", "AUT"}, 0));
        assertEquals(0.8, u.unexpectedMasterModeShare, 1e-3);
    }

    @Test
    public void aSlaveInPrimaryDirectIsBypassedAndItsMasterJudgedAlone() {
        List<List<CplmNormalizedSample>> p = pair((i, n) -> new String[]{"PRD", "AUT"}, 0);
        PairAssessment m = side(M, p), s = side(S, p);
        assertEquals(1.0, m.primaryDirectShare, 1e-9);
        assertEquals("BYPASSED", s.ownExclusion);
        assertNull(m.ownExclusion);
        assertTrue(RoleVerdict.judgedAsStandalone(m));
    }

    @Test
    public void aSlaveNotControllingExcludesBoth() {
        List<List<CplmNormalizedSample>> p = pair((i, n) -> new String[]{"IMAN (CAS)", "IMAN"}, 0);
        assertEquals("NOT_CONTROLLING", side(S, p).ownExclusion);
        assertEquals("WAITING_FOR_SLAVE", side(M, p).ownExclusion);
    }

    @Test
    public void theMastersControlErrorCountsOnlyWhileClosed() {
        // closed 75 %; the master's PV is 20 off its SP only while the slave is out of cascade
        List<List<CplmNormalizedSample>> p = pair((i, n) -> i < n / 4 ? new String[]{"AUT", "IMAN"} : new String[]{"CAS", "AUT"}, 20);
        PairAssessment m = side(M, p);
        assertNull("75 % judged is enough", m.ownExclusion);
        assertEquals(0.75, m.closedShare, 1e-3);
        assertEquals(p.get(0).size() * 3 / 4, m.ownMaskedSamples, 2);
        assertEquals("the open quarter's error is not the master's", 1.0, m.ownMaskedGoodErrorPct, 1e-9);
        assertTrue(m.ownMaskedMae < 1.0);
    }

    @Test
    public void noPartnerSamplesMeansNoPairClaim() {
        List<List<CplmNormalizedSample>> p = pair((i, n) -> new String[]{"CAS", "AUT"}, 0);
        PairAssessment s = PairEvaluator.evaluate(S, structure(S, SLAVE), p.get(1), Collections.emptyMap(), T0, END, "4h",
                null, PairHealthInput.NONE);
        assertNotNull(s);
        assertEquals("the master's mode is unknown", 1.0, s.unknownShare, 1e-9);
        assertNull(s.ownExclusion);
        assertTrue(!s.problemExists);
        PairAssessment m = PairEvaluator.evaluate(M, structure(M, MASTER), p.get(0), null, T0, END, "4h", null, PairHealthInput.NONE);
        assertEquals(1.0, m.unknownShare, 1e-9);
        assertNull(m.ownExclusion);
        assertEquals(1.0, m.ownJudgedShare, 0.0);
    }

    @Test
    public void aLoopInNoCascadeGetsNothing() {
        List<CplmNormalizedSample> own = pair((i, n) -> new String[]{"CAS", "AUT"}, 0).get(1);
        assertNull(PairEvaluator.evaluate(S, null, own, null, T0, END, "4h", null, PairHealthInput.NONE));
        CplmLoopStructure linksOnly = CplmLoopStructureParser.parse(S, null,
                "{\"peers\":[\"P1\"],\"links\":[{\"loopId\":\"P1\",\"relType\":\"PEER\",\"direction\":\"OUT\"}]}");
        assertNotNull(linksOnly);
        assertNull(PairEvaluator.evaluate(S, linksOnly, own, null, T0, END, "4h", null, PairHealthInput.NONE));
        CplmLoopStructure split = CplmLoopStructureParser.parse(S, "{\"version\":1,\"memberships\":[{\"structureId\":\"s1\","
                + "\"kind\":\"SPLIT_RANGE\",\"role\":\"VALVE_A\",\"partners\":[{\"loopId\":\"X\",\"role\":\"VALVE_B\"}]}]}", null);
        assertNotNull(split);
        assertNull("other structures: Phase 5", PairEvaluator.evaluate(S, split, own, null, T0, END, "4h", null, PairHealthInput.NONE));
        CplmLoopStructure orphan = CplmLoopStructureParser.parse(S, "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{"
                + "\"structureId\":\"s2\",\"kind\":\"CASCADE\",\"role\":\"SLAVE\",\"partners\":[]}]}", null);
        assertNull("a slave with no master loop is judged alone", PairEvaluator.evaluate(S, orphan, own, null, T0, END, "4h", null,
                PairHealthInput.NONE));
    }

    @Test
    public void aMasterWithNoSlaveSamplesReadsUnknownNotClosed() {
        // CHG-273 (lab): the slave's copies had not reached the master's key; the empty window read dominant CLOSED
        List<List<CplmNormalizedSample>> p = pair((i, n) -> new String[]{"CAS", "AUT"}, 0);
        p.set(1, new ArrayList<>());
        PairAssessment m = side(M, p);
        assertEquals(0, m.samples);
        assertEquals("UNKNOWN", m.dominantState);
        assertEquals(1.0, m.unknownShare, 1e-9);
    }

    @Test
    public void theAssessmentRoundTripsThroughJson() {
        PairAssessment m = side(M, pair((i, n) -> i < n / 4 ? new String[]{"AUT", "IMAN"} : new String[]{"CAS", "AUT"}, 20));
        ObjectNode o = new ObjectMapper().createObjectNode();
        m.write(o);
        PairAssessment back = PairAssessment.read(o);
        ObjectNode again = new ObjectMapper().createObjectNode();
        back.write(again);
        assertEquals(o.toString(), again.toString());
        assertTrue(o.has("slave_valve_mask_share") && o.has("slave_limited_swing_share"));
        assertNull(PairAssessment.read(null));
    }
}
