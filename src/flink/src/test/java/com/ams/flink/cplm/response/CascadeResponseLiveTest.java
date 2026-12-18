package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.cascade.CascadePartnerFanout;
import com.ams.flink.cplm.response.cascade.PairModelNote;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.streaming.api.operators.KeyedProcessOperator;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.KeyedOneInputStreamOperatorTestHarness;
import org.apache.flink.util.Collector;
import org.junit.Test;

import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.ConcurrentLinkedQueue;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * CHG-290 / CHG-291 / CHG-292 (loop types Phase 3), end to end through the live operator: the partner fan-out, the master's
 * outer model only while the cascade is closed and against the slave SP (its OP), the slave's inner model in CAS, both
 * loops' modes on every event, the pair notes, and a role change censoring the open event.
 */
public class CascadeResponseLiveTest {
    private static final ObjectMapper M = new ObjectMapper();
    static final String MASTER = "TIC1", SLAVE = "FIC1";
    static final String MASTER_JSON = "{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"MASTER\",\"outputDrives\":\"SLAVE_SP\",\"partners\":[{\"loopId\":\"" + SLAVE + "\",\"role\":\"SLAVE\"}]}]}";
    static final String SLAVE_JSON = "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"SLAVE\",\"outputDrives\":\"VALVE\",\"partners\":[{\"loopId\":\"" + MASTER + "\",\"role\":\"MASTER\"}]}]}";

    static final class Out {
        final List<JsonNode> results = new ArrayList<>();
        final List<PairModelNote> notes = new ArrayList<>();

        List<JsonNode> of(String loop) {
            List<JsonNode> l = new ArrayList<>();
            for (JsonNode r : results) if (loop.equals(r.path("loop_id").asText())) l.add(r);
            return l;
        }
    }

    /** The samples through the fan-out and the keyed operator, as the job wires them (fit budget lifted: it is wall-clock). */
    static Out run(List<CplmNormalizedSample> samples) throws Exception {
        KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, String> h = new KeyedOneInputStreamOperatorTestHarness<>(
                new KeyedProcessOperator<>(new CplmResponseAnalysisJob.ResponseProcessFunction(ResponseJobConfig.fromArgs(LoopTypesPhase3ParityTest.NO_FIT_BUDGET), "LIVE", "")),
                CascadePartnerFanout::key, Types.STRING);
        h.setStateBackend(new HashMapStateBackend());
        h.open();
        List<CplmNormalizedSample> fanned = new ArrayList<>();
        Collector<CplmNormalizedSample> c = new Collector<CplmNormalizedSample>() {
            public void collect(CplmNormalizedSample r) { fanned.add(r); }
            public void close() { }
        };
        CascadePartnerFanout f = new CascadePartnerFanout();
        for (CplmNormalizedSample s : samples) {
            fanned.clear();
            f.flatMap(s, c);
            for (CplmNormalizedSample x : fanned) h.processElement(new StreamRecord<>(x, x.eventTsMs));
        }
        Out out = new Out();
        for (String j : h.extractOutputValues()) out.results.add(M.readTree(j));
        ConcurrentLinkedQueue<StreamRecord<PairModelNote>> notes = h.getSideOutput(CplmResponseAnalysisJob.ResponseProcessFunction.PAIR_NOTES);
        if (notes != null) for (StreamRecord<PairModelNote> r : notes) out.notes.add(r.getValue());
        h.close();
        return out;
    }

    static LoopSim.Pair members(LoopSim.Pair p) {
        CplmLoopStructure ms = CplmLoopStructureParser.parse(MASTER, MASTER_JSON, null);
        CplmLoopStructure ss = CplmLoopStructureParser.parse(SLAVE, SLAVE_JSON, null);
        for (CplmNormalizedSample s : p.master) s.loopStructure = ms;
        for (CplmNormalizedSample s : p.slave) s.loopStructure = ss;
        return p;
    }

    @Test
    public void theMasterIsModelledAgainstTheSlaveSetPointWhileClosed() throws Exception {
        Out o = run(members(LoopSim.cascade(MASTER, SLAVE, 2 * 3600, 1800, t -> "CAS", t -> "AUT")).interleaved());
        List<JsonNode> master = o.of(MASTER);
        assertFalse("the master's set-point steps give outer events", master.isEmpty());
        boolean modelled = false;
        for (JsonNode r : master) {
            assertEquals("SLAVE_SP_TO_PV", r.path("path_id").asText());
            assertEquals("MASTER_OP_IS_THE_SLAVE_SP_WHILE_CLOSED", r.path("subgates").path("A").path("outputs").path("path_reason").asText());
            assertTrue(r.path("subgates").path("A").path("outputs").path("u_applied_available").asBoolean());
            JsonNode c = r.path("cascade");
            assertEquals("OUTER", c.path("model").asText());
            assertEquals("MASTER", c.path("role").asText());
            assertEquals(SLAVE, c.path("partner_loop_id").asText());
            assertEquals("MASTER_OP_AS_SLAVE_SP", c.path("input").asText());
            assertEquals("AUT", c.path("own_mode_at_start").asText());
            assertEquals("CAS", c.path("partner_mode_at_start").asText());
            assertEquals("CLOSED", c.path("state_at_start").asText());
            assertEquals(1.0, c.path("closed_share").asDouble(), 0);
            if (!"CENSORED".equals(r.path("evaluation_state").asText())) {
                assertEquals("PEM_REQUIRED_FOR_CLOSED_LOOP", r.path("subgates").path("D").path("outputs").path("legality").asText());
            }
            modelled |= !"NONE".equals(r.path("model_state").asText());
        }
        assertTrue("an outer model was identified", modelled);
        for (PairModelNote n : o.notes) {
            assertEquals("7f1c", n.structureId);
            assertTrue(n.loopId.equals(MASTER) ? "MASTER".equals(n.role) : "SLAVE".equals(n.role));
        }
        assertTrue("the outer model reaches the pair stage", o.notes.stream().anyMatch(n -> MASTER.equals(n.loopId)));
        for (JsonNode r : o.of(SLAVE)) {
            JsonNode c = r.path("cascade");
            assertEquals("INNER", c.path("model").asText());
            assertEquals("both modes on every event", "CAS", c.path("own_mode_at_start").asText());
            assertEquals("AUT", c.path("partner_mode_at_start").asText());
        }
    }

    @Test
    public void theOuterModelHoldsOnlyWhileTheCascadeIsClosed() throws Exception {
        // the slave leaves CAS at 700 s (100 s into the master's first event) and stays in AUT; the gateway keeps sending AUT for
        // the master (its set mode): the slave's mode decides, so the master's event ends and no later step is captured
        Out o = run(members(LoopSim.cascade(MASTER, SLAVE, 2 * 3600, 1800, t -> t < 700 ? "CAS" : "AUT", t -> "AUT")).interleaved());
        List<JsonNode> master = o.of(MASTER);
        assertEquals(1, master.size());
        JsonNode r = master.get(0);
        assertEquals("CASCADE_NOT_CLOSED", r.path("subgates").path("B").path("outputs").path("censor_reason").asText());
        assertEquals("CLOSED", r.path("cascade").path("state_at_start").asText());
        assertEquals("OPEN", r.path("cascade").path("state_at_end").asText());
        assertEquals("AUT", r.path("cascade").path("partner_mode_at_end").asText());

        // the same master samples with no structure: today's standalone rule captures every step against its OP
        LoopSim.Pair alone = LoopSim.cascade(MASTER, SLAVE, 2 * 3600, 1800, t -> t < 700 ? "CAS" : "AUT", t -> "AUT");
        List<JsonNode> standalone = run(alone.master).of(MASTER);
        assertTrue("standalone: more events", standalone.size() > master.size());
        for (JsonNode s : standalone) {
            assertEquals("OP_TO_PV", s.path("path_id").asText());
            assertTrue(s.path("cascade").isMissingNode());
        }
    }

    @Test
    public void theSlavesCascadeStepsAreInnerEventsWithBothModes() throws Exception {
        // the slave in CAS with set-point steps (the master's output), the master in AUT: every 2nd sample a master copy
        List<CplmNormalizedSample> slave = LoopSim.standalone(SLAVE, 2 * 3600);
        CplmLoopStructure ss = CplmLoopStructureParser.parse(SLAVE, SLAVE_JSON, null);
        CplmLoopStructure ms = CplmLoopStructureParser.parse(MASTER, MASTER_JSON, null);
        List<CplmNormalizedSample> in = new ArrayList<>();
        for (CplmNormalizedSample s : slave) {
            s.mode = "CAS";
            s.loopStructure = ss;
            in.add(s);
            CplmNormalizedSample m = LoopSim.sample(MASTER, "TIC", s.eventTsMs + 100, 20, 20, 50, "AUT");
            m.loopStructure = ms;
            in.add(m);
        }
        Out o = run(in);
        List<JsonNode> events = o.of(SLAVE);
        assertFalse(events.isEmpty());
        boolean cascadeStep = false;
        for (JsonNode r : events) {
            String type = r.path("subgates").path("B").path("outputs").path("event_type").asText();
            assertTrue(type, !"SERVO_STEP".equals(type));
            cascadeStep |= "CASCADE_SP_STEP".equals(type);
            JsonNode c = r.path("cascade");
            assertEquals("REMOTE", c.path("reference").asText());
            assertEquals("CAS", c.path("own_mode_at_start").asText());
            assertEquals("AUT", c.path("partner_mode_at_start").asText());
            assertEquals("CLOSED", c.path("state_at_start").asText());
            assertEquals("the slave keeps its own valve path", "OP_TO_PV", r.path("path_id").asText());
        }
        assertTrue("a CAS set-point step is a CASCADE_SP_STEP", cascadeStep);
        assertTrue("the inner model reaches the pair stage", o.notes.stream().anyMatch(n -> "SLAVE".equals(n.role)));
        assertTrue("no master events: its SP never moved", o.of(MASTER).isEmpty());
    }

    @Test
    public void aRoleChangeUnderAnOpenEventCensorsIt() throws Exception {
        // a standalone loop with an event open from its 600 s step; its cascade is confirmed at 700 s
        List<CplmNormalizedSample> s = LoopSim.standalone(SLAVE, 3600);
        CplmLoopStructure ss = CplmLoopStructureParser.parse(SLAVE, SLAVE_JSON, null);
        for (CplmNormalizedSample x : s) if (x.eventTsMs >= LoopSim.T0_MS + 700_000) x.loopStructure = ss;
        List<JsonNode> r = run(s).of(SLAVE);
        assertFalse(r.isEmpty());
        assertEquals("CONTEXT_CHANGED", r.get(0).path("subgates").path("B").path("outputs").path("censor_reason").asText());
        assertTrue("it ran under the standalone rule: no stamp", r.get(0).path("cascade").isMissingNode());
        for (int i = 1; i < r.size(); i++) assertEquals("INNER", r.get(i).path("cascade").path("model").asText());
    }
}
