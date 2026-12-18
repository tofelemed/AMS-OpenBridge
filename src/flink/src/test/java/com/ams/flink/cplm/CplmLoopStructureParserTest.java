package com.ams.flink.cplm;

import com.ams.flink.cplm.config.ConfigRejections;
import org.junit.Test;

import java.util.AbstractMap;
import java.util.Collections;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/** CHG-261: {@code cplm.loop.structure} and the {@code links} of {@code cplm.loop.evidence} as the engine reads them. */
public class CplmLoopStructureParserTest {

    static final String SLAVE = "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"SLAVE\",\"outputDrives\":\"VALVE\",\"validFrom\":\"2026-12-18T00:00:00Z\","
            + "\"partners\":[{\"loopId\":\"TIC10403\",\"role\":\"MASTER\"}]}]}";
    static final String MASTER = "{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"MASTER\",\"outputDrives\":\"SLAVE_SP\",\"validFrom\":\"2026-12-18T00:00:00Z\","
            + "\"partners\":[{\"loopId\":\"FIC10401\",\"role\":\"SLAVE\"}]}]}";
    static final String EVIDENCE_WITH_LINKS = "{\"hasPeerLinks\":true,\"hasStepTest\":false,\"peers\":[\"TIC10403\",\"PIC2\"],"
            + "\"links\":[{\"loopId\":\"TIC10403\",\"relType\":\"UPSTREAM_OF\",\"direction\":\"IN\"},"
            + "{\"loopId\":\"PIC2\",\"relType\":\"PEER\",\"direction\":\"OUT\"}]}";

    @Test
    public void aCascadeSlave() {
        CplmLoopStructure s = CplmLoopStructureParser.parse("FIC10401", SLAVE, null);
        assertNotNull(s);
        assertEquals(1, s.version);
        assertEquals("CAS", s.normalMode);
        assertEquals(1, s.memberships.length);
        CplmLoopStructure.Membership m = s.memberships[0];
        assertEquals("7f1c", m.structureId);
        assertEquals("CASCADE", m.kind);
        assertEquals("SLAVE", m.role);
        assertEquals("VALVE", m.outputDrives);
        assertEquals(java.time.Instant.parse("2026-12-18T00:00:00Z").toEpochMilli(), m.validFromMs);
        assertEquals(1, m.partners.length);
        assertEquals("TIC10403", m.partners[0].loopId);
        assertEquals("MASTER", m.partners[0].role);
        assertEquals(0, s.links.length);
    }

    @Test
    public void aCascadeMasterDrivingTheSlaveSetPoint() {
        CplmLoopStructure s = CplmLoopStructureParser.parse("TIC10403", MASTER, null);
        assertNotNull(s);
        assertEquals("AUT", s.normalMode);
        assertEquals("MASTER", s.memberships[0].role);
        assertEquals("SLAVE_SP", s.memberships[0].outputDrives);
        assertEquals("FIC10401", s.memberships[0].partners[0].loopId);
    }

    @Test
    public void everyExplicitEmptyValueMeansNoStructure() {
        for (String empty : new String[]{null, "", "  ", "null", "{}", "\"\"", "{\"version\":1}", "{\"version\":1,\"memberships\":[]}",
                "{\"version\":1,\"normalMode\":null,\"memberships\":[]}"}) {
            assertNull("[" + empty + "]", CplmLoopStructureParser.parse("FIC1", empty, null));
            assertNull("[" + empty + "] with evidence that has no links",
                    CplmLoopStructureParser.parse("FIC1", empty, "{\"hasPeerLinks\":false,\"peers\":[]}"));
        }
    }

    @Test
    public void aMalformedOrUnknownValueIsLeftOutNeverThrown() {
        long before = ConfigRejections.total("LOOP_STRUCTURE_REJECTED");
        for (String bad : new String[]{"{not json", "[1,2]", "42", "{\"version\":2,\"normalMode\":\"CAS\"}", "{\"version\":\"x\"}",
                "{\"memberships\":{\"kind\":\"CASCADE\"}}", "{\"memberships\":[\"CASCADE\"]}",
                "{\"memberships\":[{\"kind\":\"TRIANGLE\",\"role\":\"SLAVE\"}]}", "{\"memberships\":[{\"kind\":\"CASCADE\",\"role\":\"BOSS\"}]}"}) {
            assertNull("[" + bad + "]", CplmLoopStructureParser.parse("BAD1", bad, null));
        }
        assertTrue("counted", ConfigRejections.total("LOOP_STRUCTURE_REJECTED") > before);

        // the readable rest of a value still applies
        CplmLoopStructure s = CplmLoopStructureParser.parse("BAD2", "{\"normalMode\":\"BOGUS\",\"memberships\":["
                + "{\"kind\":\"cascade\",\"role\":\"slave\",\"outputDrives\":\"HYDRAULIC\",\"validFrom\":\"yesterday\","
                + "\"partners\":[{\"loopId\":\"\",\"role\":\"MASTER\"},{\"loopId\":\"TIC1\",\"role\":\"master\"}]},"
                + "{\"kind\":\"CASCADE\"}]}", null);
        assertNotNull(s);
        assertNull("an unknown normal mode is dropped", s.normalMode);
        assertEquals("the membership without a role is dropped", 1, s.memberships.length);
        assertEquals("SLAVE", s.memberships[0].role);
        assertNull("an unknown output is dropped", s.memberships[0].outputDrives);
        assertEquals(0, s.memberships[0].validFromMs);
        assertEquals(1, s.memberships[0].partners.length);
        assertEquals("TIC1", s.memberships[0].partners[0].loopId);

        // logged once: the same problem again does not count again
        long counted = ConfigRejections.total("LOOP_STRUCTURE_REJECTED");
        CplmLoopStructureParser.parse("BAD1", "{not json", null);
        assertEquals(counted, ConfigRejections.total("LOOP_STRUCTURE_REJECTED"));
    }

    @Test
    public void theTypedLinksOfTheEvidence() {
        CplmLoopStructure s = CplmLoopStructureParser.parse("FIC10401", "", EVIDENCE_WITH_LINKS);
        assertNotNull("links alone are a structure", s);
        assertNull(s.normalMode);
        assertEquals(0, s.memberships.length);
        assertEquals(2, s.links.length);
        assertEquals("TIC10403", s.links[0].loopId);
        assertEquals("UPSTREAM_OF", s.links[0].relType);
        assertEquals("IN", s.links[0].direction);
        assertEquals("PIC2", s.links[1].loopId);
        assertEquals("PEER", s.links[1].relType);
        assertEquals("OUT", s.links[1].direction);

        CplmLoopStructure both = CplmLoopStructureParser.parse("FIC10401", SLAVE, EVIDENCE_WITH_LINKS);
        assertEquals(1, both.memberships.length);
        assertEquals(2, both.links.length);
    }

    @Test
    public void badLinksAreLeftOutAndAnOlderEvidenceHasNone() {
        assertNull("an evidence value from an older cplm-api (no links)",
                CplmLoopStructureParser.parse("FIC1", null, "{\"hasPeerLinks\":true,\"peers\":[\"PIC2\"]}"));
        assertNull(CplmLoopStructureParser.parse("FIC1", null, "{\"links\":\"PIC2\"}"));
        assertNull(CplmLoopStructureParser.parse("FIC1", null, "not json"));
        CplmLoopStructure s = CplmLoopStructureParser.parse("FIC1", null, "{\"links\":["
                + "{\"loopId\":\"FIC1\",\"relType\":\"PEER\",\"direction\":\"OUT\"},"        // itself
                + "{\"loopId\":\"PIC2\",\"relType\":\"PEER\",\"direction\":\"SIDEWAYS\"},"    // bad direction
                + "{\"loopId\":\"PIC2\",\"direction\":\"OUT\"},"                               // no type
                + "{\"loopId\":\"PIC2\",\"relType\":\"peer\",\"direction\":\"out\"},"
                + "{\"loopId\":\"PIC2\",\"relType\":\"PEER\",\"direction\":\"OUT\"}]}");          // repeated
        assertNotNull(s);
        assertEquals(1, s.links.length);
        assertEquals("PEER", s.links[0].relType);
    }

    @Test
    public void theLinksChangeNothingInThePeers() {
        String withoutLinks = "{\"hasPeerLinks\":true,\"hasStepTest\":false,\"peers\":[\"TIC10403\",\"PIC2\"]}";
        Map<String, List<String>> before = CplmPeerFanoutSupport.peersByLoop(Collections.singletonList(
                (Map.Entry<String, String>) new AbstractMap.SimpleEntry<>("FIC10401:cplm.loop.evidence", withoutLinks)));
        Map<String, List<String>> after = CplmPeerFanoutSupport.peersByLoop(Collections.singletonList(
                (Map.Entry<String, String>) new AbstractMap.SimpleEntry<>("FIC10401:cplm.loop.evidence", EVIDENCE_WITH_LINKS)));
        assertEquals(before, after);
        assertEquals(List.of("TIC10403", "PIC2"), after.get("FIC10401"));
    }

    @Test
    public void readsTheLoopsOwnKeysFromALookup() {
        CplmDynamicsParameterSetSupport.MapLookup lookup = new CplmDynamicsParameterSetSupport.MapLookup();
        lookup.put("cplm.loop.structure", MASTER);                                   // the envelope's bare key: another loop's
        lookup.put("FIC10401:cplm.loop.structure", SLAVE);
        lookup.put("FIC10401:cplm.loop.evidence", EVIDENCE_WITH_LINKS);
        CplmLoopStructure s = CplmLoopStructureParser.of("FIC10401", lookup);
        assertEquals("SLAVE", s.memberships[0].role);
        assertEquals(2, s.links.length);
        assertNull("a loop without keys has none", CplmLoopStructureParser.of("OTHER", lookup));
        lookup.put("FIC10401:cplm.loop.structure", "");
        lookup.put("FIC10401:cplm.loop.evidence", "{\"peers\":[],\"links\":[]}");
        assertNull("the explicit empty value clears it", CplmLoopStructureParser.of("FIC10401", lookup));
        assertNull(CplmLoopStructureParser.of("FIC10401", key -> { throw new IllegalStateException("state read failed"); }));
    }
}
