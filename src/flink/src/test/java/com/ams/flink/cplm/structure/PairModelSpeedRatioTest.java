package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-294 (loop types Phase 3, item 3.4): the Long job's pair measures take the model-based speed ratio the envelope carries
 * (the Response job's pair record, stored and published by cplm-api) in place of the Phase 2 integral-time proxy; without a
 * pair record, or when the models could not resolve it, the proxy stays (and the pair JSON is the Phase 2 one).
 */
public class PairModelSpeedRatioTest {

    static String withRatio(String json, String ratio) {
        return json.replace("\"partners\":", "\"speedRatio\":" + ratio + ",\"partners\":");
    }

    static PairAssessment side(String loop, String json, List<List<CplmNormalizedSample>> p) {
        boolean master = PairEvaluatorTest.M.equals(loop);
        CplmLoopStructure st = CplmLoopStructureParser.parse(loop, json, null);
        CplmLoopStructure.Membership m = st.memberships[0];
        m.slaveSpLow = 0.0;
        m.slaveSpHigh = 200.0;
        Map<String, List<CplmNormalizedSample>> peers = new HashMap<>();
        peers.put(master ? PairEvaluatorTest.S : PairEvaluatorTest.M, p.get(master ? 1 : 0));
        return PairEvaluator.evaluate(loop, st, p.get(master ? 0 : 1), peers, PairEvaluatorTest.T0, PairEvaluatorTest.END, "4h", null,
                PairHealthInput.NONE);
    }

    @Test
    public void theEnvelopesSpeedRatioIsParsed() {
        String r = "{\"value\":2.5,\"state\":\"POOR\",\"basis\":\"MODEL\",\"reason\":null,\"atMs\":1797000000000,"
                + "\"innerEventId\":\"a\",\"outerEventId\":\"b\"}";
        CplmLoopStructure.Membership m = CplmLoopStructureParser.parse(PairEvaluatorTest.M, withRatio(PairEvaluatorTest.MASTER, r), null).memberships[0];
        assertEquals(2.5, m.speedRatio, 0);
        assertEquals("POOR", m.speedRatioState);
        assertNull(m.speedRatioReason);
        assertEquals(1797000000000L, (long) m.speedRatioAtMs);
        CplmLoopStructure.Membership nr = CplmLoopStructureParser.parse(PairEvaluatorTest.M, withRatio(PairEvaluatorTest.MASTER,
                "{\"value\":null,\"state\":\"NOT_RESOLVABLE\",\"reason\":\"SAMPLES_TOO_SLOW\",\"atMs\":1}"), null).memberships[0];
        assertNull(nr.speedRatio);
        assertEquals("SAMPLES_TOO_SLOW", nr.speedRatioReason);
        CplmLoopStructure.Membership bad = CplmLoopStructureParser.parse(PairEvaluatorTest.M, withRatio(PairEvaluatorTest.MASTER,
                "{\"value\":9,\"state\":\"MAYBE\"}"), null).memberships[0];
        assertNull("an unknown state is ignored", bad.speedRatioState);
        assertNull(bad.speedRatio);
        CplmLoopStructure.Membership none = CplmLoopStructureParser.parse(PairEvaluatorTest.M, PairEvaluatorTest.MASTER, null).memberships[0];
        assertNull(none.speedRatioState);
        assertEquals("the partner is still read", PairEvaluatorTest.S, none.partners[0].loopId);
    }

    @Test
    public void aResolvedModelRatioReplacesTheIntegralTimeProxyOnBothSides() throws Exception {
        List<List<CplmNormalizedSample>> p = PairEvaluatorTest.pair((i, n) -> new String[]{"CAS", "AUT"}, 0);
        String r = "{\"value\":2.5,\"state\":\"POOR\",\"basis\":\"MODEL\",\"reason\":null,\"atMs\":1}";
        PairAssessment m = side(PairEvaluatorTest.M, withRatio(PairEvaluatorTest.MASTER, r), p);
        PairAssessment s = side(PairEvaluatorTest.S, withRatio(PairEvaluatorTest.SLAVE, r), p);
        assertEquals(2.5, m.speedRatio, 0);
        assertEquals("POOR", m.speedRatioState);
        assertEquals("MODEL", m.speedRatioBasis);
        assertEquals("POOR", m.speedRatioModelState);
        assertEquals("one pair, one answer", PairEvaluatorTest.pairJson(m), PairEvaluatorTest.pairJson(s));
        PairAssessment back = PairAssessment.read(new ObjectMapper().readTree(json(m)));
        assertEquals("POOR", back.speedRatioModelState);
        assertEquals("MODEL", back.speedRatioBasis);
    }

    @Test
    public void anUnresolvedModelRatioKeepsTheProxyAndSaysWhy() throws Exception {
        List<List<CplmNormalizedSample>> p = PairEvaluatorTest.pair((i, n) -> new String[]{"CAS", "AUT"}, 0);
        String r = "{\"value\":null,\"state\":\"NOT_RESOLVABLE\",\"reason\":\"SAMPLES_TOO_SLOW\",\"atMs\":1}";
        PairAssessment m = side(PairEvaluatorTest.M, withRatio(PairEvaluatorTest.MASTER, r), p);
        assertEquals("the Phase 2 proxy (integral times 600 / 20)", 30.0, m.speedRatio, 1e-9);
        assertEquals("GOOD", m.speedRatioState);
        assertEquals("INTEGRAL_TIME", m.speedRatioBasis);
        assertEquals("NOT_RESOLVABLE", m.speedRatioModelState);
        assertEquals("SAMPLES_TOO_SLOW", m.speedRatioModelReason);
        assertTrue(json(m).contains("\"speed_ratio_model_reason\":\"SAMPLES_TOO_SLOW\""));
    }

    @Test
    public void withoutAPairRecordThePairJsonIsThePhase2One() throws Exception {
        List<List<CplmNormalizedSample>> p = PairEvaluatorTest.pair((i, n) -> new String[]{"CAS", "AUT"}, 0);
        PairAssessment plain = side(PairEvaluatorTest.M, PairEvaluatorTest.MASTER, p);
        String j = json(plain);
        assertFalse(j.contains("speed_ratio_model"));
        assertEquals("INTEGRAL_TIME", plain.speedRatioBasis);
        assertEquals(30.0, plain.speedRatio, 1e-9);
        assertNull(PairAssessment.read(new ObjectMapper().readTree(j)).speedRatioModelState);
    }

    static String json(PairAssessment a) {
        ObjectNode o = new ObjectMapper().createObjectNode();
        a.write(o);
        return o.toString();
    }
}
