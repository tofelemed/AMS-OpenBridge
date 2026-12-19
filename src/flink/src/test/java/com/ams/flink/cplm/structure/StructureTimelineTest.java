package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.CplmParameterUpdateReader;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Base64;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * CHG-344 / CHG-347 / CHG-348 (loop types Phase 4): the structure valid at a time, the bounded pair context built from
 * it, and the pair record's state segments.
 */
public class StructureTimelineTest {
    private static final ObjectMapper M = new ObjectMapper();
    static final String MASTER = "TIC-1", SLAVE = "FIC-2";
    static final long T1 = 1_000_000L, T2 = 2_000_000L;

    static String structure(String loop, String validFrom) {
        boolean master = MASTER.equals(loop);
        return "{\"version\":1,\"normalMode\":\"" + (master ? "AUT" : "CAS") + "\",\"memberships\":[{\"structureId\":\"s-1\",\"kind\":\"CASCADE\","
                + "\"role\":\"" + (master ? "MASTER" : "SLAVE") + "\",\"outputDrives\":\"" + (master ? "SLAVE_SP" : "VALVE") + "\""
                + (validFrom == null ? "" : ",\"validFrom\":\"" + validFrom + "\"")
                + ",\"partners\":[{\"loopId\":\"" + (master ? SLAVE : MASTER) + "\",\"role\":\"" + (master ? "SLAVE" : "MASTER") + "\"}]}]}";
    }

    /** cplm-api's list: the slave a member in [T1, T2) only; the master from T1, open. */
    static String segments() {
        return "[{\"loop_id\":\"" + SLAVE + "\",\"from_ms\":" + T1 + ",\"to_ms\":" + T2 + ",\"structure\":" + M.valueToTree(structure(SLAVE, null)) + "},"
                + "{\"loop_id\":\"" + MASTER + "\",\"from_ms\":" + T1 + ",\"to_ms\":null,\"structure\":" + structure(MASTER, null) + "}]";
    }

    static CplmDynamicsParameterSetSupport.Lookup registry(String slaveStructure) {
        List<String> envelopes = new ArrayList<>();
        StringBuilder p = new StringBuilder("[{\"name\":\"cplm.loop.evidence\",\"value\":\"{\\\"peers\\\":[]}\"}");
        if (slaveStructure != null) p.append(",{\"name\":\"cplm.loop.structure\",\"value\":").append(M.valueToTree(slaveStructure).toString()).append('}');
        envelopes.add("{\"calcInstanceId\":\"" + SLAVE + "\",\"parameters\":" + p.append(']') + "}");
        return CplmParameterUpdateReader.lookupFrom(envelopes);
    }

    static String role(CplmLoopStructure s) {
        return s == null || s.memberships == null || s.memberships.length == 0 ? null : s.memberships[0].role;
    }

    @Test
    public void aListedLoopHasTheStructureOfItsPeriod() throws Exception {
        StructureTimeline t = StructureTimeline.fromB64(Base64.getEncoder().encodeToString(segments().getBytes(StandardCharsets.UTF_8)));
        CplmDynamicsParameterSetSupport.Lookup lookup = registry(structure(SLAVE, null));
        assertTrue(t.lists(SLAVE) && t.lists(MASTER));
        assertNull("before the period: links only, no membership", role(t.at(SLAVE, T1 - 1, lookup)));
        assertEquals("SLAVE", role(t.at(SLAVE, T1, lookup)));
        assertEquals("CAS", t.at(SLAVE, T1 + 5, lookup).normalMode);
        assertNull("the period ends at to_ms, whatever the registry says now", role(t.at(SLAVE, T2, lookup)));
        assertEquals("MASTER", role(t.at(MASTER, T2 + 99_000_000L, lookup)));
        assertEquals(MASTER, t.partnerAt(SLAVE, T1, lookup));
        assertNull(t.partnerAt(SLAVE, T2, lookup));
        assertEquals(Collections.singleton(MASTER), t.partners(SLAVE, 0, T1 + 1, lookup));
        assertTrue("no overlap, no partner", t.partners(SLAVE, T2, T2 + 10, lookup).isEmpty());
        assertTrue("the same instance per period", t.at(SLAVE, T1, lookup) == t.at(SLAVE, T1 + 9, lookup));
    }

    @Test
    public void aLoopNotListedReadsTheRegistryWithoutFutureMemberships() {
        CplmDynamicsParameterSetSupport.Lookup lookup = registry(structure(SLAVE, "1970-01-01T00:16:40Z"));      // valid from T1
        StructureTimeline t = StructureTimeline.EMPTY;
        assertTrue(t.isEmpty());
        assertNull("before valid-from the membership did not exist", role(t.at(SLAVE, T1 - 1, lookup)));
        assertEquals("SLAVE", role(t.at(SLAVE, T1, lookup)));
        assertEquals(Collections.singleton(MASTER), t.partners(SLAVE, 0, T2, lookup));
        assertTrue("a standalone loop has no partner", t.partners("PIC-9", 0, T2, lookup).isEmpty());
        assertNull(t.at("PIC-9", T1, registry(null)));
    }

    @Test
    public void badInputIsRefused() {
        assertTrue(StructureTimeline.fromB64(null).isEmpty());
        assertTrue(StructureTimeline.fromB64(" ").isEmpty());
        for (String bad : new String[]{"{}", "[{\"from_ms\":1}]", "[{\"loop_id\":\"A\"}]"}) {
            try {
                StructureTimeline.fromB64(Base64.getEncoder().encodeToString(bad.getBytes(StandardCharsets.UTF_8)));
                fail("accepted " + bad);
            } catch (IllegalArgumentException expected) {
                assertTrue(expected.getMessage().contains("structures"));
            }
        }
        try {
            StructureTimeline.fromB64("%%%");
            fail("accepted non-base64");
        } catch (IllegalArgumentException expected) {
            assertNotNull(expected.getMessage());
        }
    }

    static CplmNormalizedSample sample(String loop, long ts, String mode, double pv, double sp, double op) {
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = loop;
        s.loopType = MASTER.equals(loop) ? "TIC" : "FIC";
        s.site = "hdpe";
        s.eventTsMs = ts;
        s.pv = pv;
        s.sp = sp;
        s.op = op;
        s.mode = mode;
        s.quality = "GOOD";
        s.isValid = true;
        return s;
    }

    /** The bounded pair context: partner copies only while the loop names the partner; a pair record with state segments. */
    @Test
    public void thePairContextGivesTheWindowItsPairRecordAndSegments() throws Exception {
        StructureTimeline t = StructureTimeline.parse(M.readTree(segments()));
        CplmDynamicsParameterSetSupport.Lookup lookup = registry(null);
        List<CplmNormalizedSample> slave = new ArrayList<>(), master = new ArrayList<>();
        for (long ts = T1 - 100_000; ts < T2; ts += 10_000) {
            boolean open = ts >= T1 + 300_000 && ts < T1 + 500_000;
            slave.add(sample(SLAVE, ts, open ? "AUT" : "CAS", 50, 50, 40));
            master.add(sample(MASTER, ts + 1, "AUT", 80, 80, 50));
        }
        Map<String, List<CplmNormalizedSample>> partners = new HashMap<>();
        partners.put(MASTER, master);
        PairContext pc = new PairContext(t, lookup, partners);
        pc.stamp(SLAVE, slave);
        assertNull("stamped with the structure of its time", role(slave.get(0).loopStructure));
        assertEquals("SLAVE", role(slave.get(slave.size() - 1).loopStructure));
        List<CplmNormalizedSample> copies = pc.copiesFor(SLAVE).get(MASTER);
        for (CplmNormalizedSample c : copies) {
            assertTrue("only while the slave names the master", c.eventTsMs >= T1);
            assertEquals(SLAVE, c.peerOfLoopId);
            assertEquals("MASTER", role(c.loopStructure));
        }
        PairAssessment a = pc.evaluate(SLAVE, slave, T1 - 100_000, T2, "12h", null);
        assertNotNull("a cascade member gets its pair record", a);
        assertEquals("SLAVE", a.role);
        assertTrue("the slave's AUT spell is open time", a.openShare + a.openSlaveManualShare > 0);
        assertNotNull(a.stateSegState);
        assertTrue(a.stateSegState.length >= 3);
        for (int i = 1; i < a.stateSegState.length; i++) {
            assertEquals("runs touch", a.stateSegTo[i - 1], a.stateSegFrom[i]);
            assertFalse("a run is one state", a.stateSegState[i].equals(a.stateSegState[i - 1]));
        }

        // round trip through the result JSON
        ObjectNode o = M.createObjectNode();
        a.write(o);
        JsonNode segs = o.path("state_segments");
        assertEquals(a.stateSegState.length, segs.size());
        assertEquals(a.stateSegFrom[0], segs.get(0).path("from_ms").asLong());
        assertFalse(o.path("state_segments_truncated").asBoolean());
        PairAssessment back = PairAssessment.read(o);
        assertTrue(Arrays.equals(a.stateSegFrom, back.stateSegFrom));
        assertTrue(Arrays.equals(a.stateSegState, back.stateSegState));

        // a loop in no structure: no record, no copies
        PairContext none = new PairContext(StructureTimeline.EMPTY, lookup, Collections.<String, List<CplmNormalizedSample>>emptyMap());
        List<CplmNormalizedSample> alone = new ArrayList<>(Collections.singletonList(sample("PIC-9", T1, "AUT", 1, 1, 1)));
        none.stamp("PIC-9", alone);
        assertNull(none.evaluate("PIC-9", alone, T1, T2, "12h", null));
    }

    /** A pair record without segments (older results, a standalone loop) writes no segment keys. */
    @Test
    public void noSegmentsNoKeys() {
        PairAssessment a = new PairAssessment();
        ObjectNode o = M.createObjectNode();
        a.write(o);
        assertFalse(o.has("state_segments"));
        assertFalse(o.has("state_segments_truncated"));
        assertNull(PairAssessment.read(o).stateSegState);
    }
}
