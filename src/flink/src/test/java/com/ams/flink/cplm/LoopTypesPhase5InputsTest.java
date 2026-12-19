package com.ams.flink.cplm;

import com.ams.flink.cplm.contract.TupleCodec;
import com.ams.flink.cplm.structure.MemberSignals;
import com.ams.flink.cplm.structure.TypeAssessment;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.util.AbstractMap;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

import static org.junit.Assert.*;

/**
 * CHG-359 (loop types Phase 5, item 5.1): member signals on the sample, the structure settings, the fan-out of the member
 * loops, savepoint evolution of Membership, the assessment's JSON, and the Long calculation end to end for a ratio slave.
 */
public class LoopTypesPhase5InputsTest {
    private static final String BASE = "{\"loop_id\":\"P1\",\"event_ts_ms\":1797000000000,\"pv\":5,\"sp\":5,\"op\":30,\"mode\":\"1\","
            + "\"quality\":\"GOOD\",\"loop_type\":\"PIC\"";

    @Test
    public void memberSignalsFromTheRolesBlockAndFromTopLevelNumbers() {
        String v11 = BASE + ",\"vp_b\":37.5,\"schema_version\":\"1.1\",\"roles\":{\"pv\":{\"value\":5,\"quality\":\"GOOD\"},"
                + "\"vp_b\":{\"value\":37.5,\"sample_ts_ms\":1796999996000,\"quality\":\"BAD\",\"age_ms\":4000}}}";
        CplmNormalizedSample a = TupleCodec.fromJson(v11);
        assertTrue(a.isValid);
        assertEquals("BAD", a.role("vp_b").quality);
        assertNull("a BAD member signal is no value", MemberSignals.value(a, MemberSignals.VP_B));
        CplmNormalizedSample b = TupleCodec.fromJson(BASE + ",\"sel\":1.0,\"ff\":2.5}");
        assertEquals(1.0, MemberSignals.value(b, MemberSignals.SEL), 0);
        assertEquals(2.5, MemberSignals.value(b, MemberSignals.FF), 0);
        assertEquals("LEGACY_TUPLE", b.role("ff").provenance);
        CplmNormalizedSample c = TupleCodec.fromJson(BASE + "}");
        for (String r : TupleCodec.MEMBER_SIGNALS) assertNull(r, c.role(r));
        assertEquals("a tuple without member signals keeps its five roles", 4, c.roles.size());   // pv sp op mode
        CplmNormalizedSample old = TupleCodec.fromJson(BASE + ",\"vp_b\":1,\"schema_version\":\"1.1\",\"roles\":{\"vp_b\":"
                + "{\"value\":1,\"quality\":\"GOOD\",\"age_ms\":45000}}}");
        assertNull("older than 30 s: no value", MemberSignals.value(old, MemberSignals.VP_B));
    }

    @Test
    public void structureSettingsAreParsedOnlyForPhase5Kinds() {
        String json = "{\"version\":1,\"memberships\":[{\"structureId\":\"s\",\"kind\":\"SPLIT_RANGE\",\"role\":\"MASTER\",\"partners\":[],"
                + "\"settings\":{\"aClosedAt\":50,\"aOpenAt\":100,\"bClosedAt\":50,\"bOpenAt\":0,\"splitDeadBand\":2,\"ratio\":-1,"
                + "\"selector\":\"low\"}},{\"structureId\":\"c\",\"kind\":\"CASCADE\",\"role\":\"SLAVE\",\"partners\":[],"
                + "\"settings\":{\"ratio\":2}}]}";
        CplmLoopStructure s = CplmLoopStructureParser.parse("P1", json, null);
        CplmLoopStructure.Membership m = s.memberships[0];
        assertEquals(50.0, m.aClosedAt, 0);
        assertEquals(0.0, m.bOpenAt, 0);
        assertEquals(2.0, m.splitDeadBand, 0);
        assertNull("not > 0", m.ratio);
        assertEquals("LOW", m.selector);
        assertNull("a cascade has no settings", s.memberships[1].ratio);
    }

    @Test
    public void theFanOutRoutesTheWildFlowAndValveLoopsToTheJudgedLoop() {
        String ratio = "{\"version\":1,\"memberships\":[{\"structureId\":\"r\",\"kind\":\"RATIO\",\"role\":\"RATIO_SLAVE\","
                + "\"partners\":[{\"loopId\":\"W1\",\"role\":\"WILD_FLOW\"}]}]}";
        String wild = "{\"version\":1,\"memberships\":[{\"structureId\":\"r\",\"kind\":\"RATIO\",\"role\":\"WILD_FLOW\","
                + "\"partners\":[{\"loopId\":\"R1\",\"role\":\"RATIO_SLAVE\"}]}]}";
        String over = "{\"version\":1,\"memberships\":[{\"structureId\":\"o\",\"kind\":\"OVERRIDE\",\"role\":\"CANDIDATE\","
                + "\"partners\":[{\"loopId\":\"P2\",\"role\":\"CANDIDATE\"}]}]}";
        List<Map.Entry<String, String>> entries = Arrays.asList(
                new AbstractMap.SimpleEntry<>("R1:" + CplmLoopStructure.ATTR, ratio),
                new AbstractMap.SimpleEntry<>("W1:" + CplmLoopStructure.ATTR, wild),
                new AbstractMap.SimpleEntry<>("F1:" + CplmLoopStructure.ATTR, over));
        Map<String, List<String>> p = CplmPeerFanoutSupport.partnersByLoop(entries);
        assertEquals(Collections.singletonList("W1"), p.get("R1"));
        assertNull("the wild flow loop is judged alone and needs nothing", p.get("W1"));
        // R02 H7 (CHG-405): the override's actuator owner (the first candidate by loop id) gets the other candidates' outputs
        assertEquals(Collections.singletonList("P2"), p.get("F1"));
    }

    @Test
    public void aMembershipSavedBeforePhase5RestoresWithoutItsSettings() throws Exception {
        Set<String> missing = new HashSet<>(Arrays.asList("ratio", "ratioLowWildFlow", "aClosedAt", "aOpenAt", "bClosedAt",
                "bOpenAt", "splitDeadBand", "wildFlowLow", "wildFlowHigh", "selector"));
        CplmLoopStructure.Membership r = LoopTypesPhase3StateTest.restoreWithout(missing,
                CplmLoopStructureParser.parse("TIC1", LoopTypesPhase3StateTest.MASTER, null).memberships[0]);
        assertEquals("CASCADE", r.kind);
        assertEquals(5.5, r.speedRatio, 0);
        assertNull(r.aClosedAt);
        assertNull(r.selector);
    }

    @Test
    public void theAssessmentRoundTripsAndLeavesOutNulls() {
        TypeAssessment a = new TypeAssessment();
        a.kind = "SPLIT_RANGE";
        a.role = "MASTER";
        a.valves = new ArrayList<>();
        TypeAssessment.Valve v = new TypeAssessment.Valve();
        v.valve = "B";
        v.state = "STUCK";
        a.valves.add(v);
        a.flag("VALVE_B_STUCK");
        ObjectNode out = new ObjectMapper().createObjectNode();
        a.write(out);
        String json = out.toString();
        assertTrue(json, json.startsWith("{\"method_id\":\"structure-type/v1\",\"kind\":\"SPLIT_RANGE\""));
        assertFalse(json, json.contains("null"));
        TypeAssessment back = TypeAssessment.read(out);
        assertEquals("STUCK", back.valves.get(0).state);
        assertEquals(json, roundTrip(back));
        assertNull(TypeAssessment.read(null));
    }

    private static String roundTrip(TypeAssessment a) {
        ObjectNode o = new ObjectMapper().createObjectNode();
        a.write(o);
        return o.toString();
    }

    @Test
    public void theLongCalculationAddsTheStructureOnlyForAJudgedRole() {
        String ratio = "{\"version\":1,\"memberships\":[{\"structureId\":\"r\",\"kind\":\"RATIO\",\"role\":\"RATIO_SLAVE\","
                + "\"partners\":[{\"loopId\":\"W1\",\"role\":\"WILD_FLOW\"}],\"settings\":{\"ratio\":0.08,\"ratioBasis\":\"VOLUME\",\"ratioBias\":0}}]}";
        CplmLoopStructure st = CplmLoopStructureParser.parse("R1", ratio, null);
        long t0 = 1_797_000_000_000L;
        List<CplmNormalizedSample> own = new ArrayList<>(), peers = new ArrayList<>();
        for (int i = 0; i < 2880; i++) {                       // 4 h at 5 s
            CplmNormalizedSample s = sample("R1", t0 + i * 5000L, 1.6 + 0.01 * Math.sin(i / 7.0), 1.6, 40 + Math.sin(i / 9.0), "CAS");
            s.loopStructure = st;
            own.add(s);
            CplmNormalizedSample w = sample("W1", t0 + i * 5000L, 20, 20, 50, "AUT");
            w.peerOfLoopId = "R1";
            peers.add(w);
        }
        long mark = t0 + 2880 * 5000L;
        List<CplmLongDiagnosticsResult> r = LongMarkCalculator.compute("R1", own, peers, mark, null, null);
        assertFalse(r.isEmpty());
        TypeAssessment a = r.get(0).structure;
        assertNotNull(a);
        assertEquals("PARTNER_LOOP", a.wildFlowSource);
        assertEquals("OK", a.ratioErrorState);
        assertTrue(r.get(0).toJson().contains("\"structure\":{\"method_id\":\"structure-type/v1\""));
        for (CplmNormalizedSample s : own) s.loopStructure = null;
        for (CplmLongDiagnosticsResult x : LongMarkCalculator.compute("R1", own, peers, mark, null, null)) assertNull(x.structure);
    }

    private static CplmNormalizedSample sample(String loop, long ts, double pv, double sp, double op, String mode) {
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = loop;
        s.eventTsMs = ts;
        s.pv = pv;
        s.sp = sp;
        s.op = op;
        s.mode = mode;
        s.quality = "GOOD";
        s.loopType = "FIC";
        return s;
    }
}
