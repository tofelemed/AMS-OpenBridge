package com.ams.flink.cplm.ondemand;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.CplmParameterUpdateReader;
import com.ams.flink.cplm.structure.PairContext;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-347 (loop types Phase 4, item 4.4): the on-demand evaluation (Window Inspector) of a cascade member reads the
 * partner's samples and the structure of the window's time, and answers the pair record (state, segments, partner); a
 * request without structures - every standalone loop, and an older cplm-api - is evaluated exactly as before.
 */
public class OnDemandPairTest {
    private static final ObjectMapper M = new ObjectMapper();
    static final String RUN = EvaluationRequestTest.RUN;
    static final long FROM = EvaluationRequestTest.FROM, TO = EvaluationRequestTest.TO;
    static final String SLAVE = "FIC-101", MASTER = "TIC-100";

    static final String SLAVE_JSON = "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{\"structureId\":\"s-9\",\"kind\":\"CASCADE\","
            + "\"role\":\"SLAVE\",\"outputDrives\":\"VALVE\",\"partners\":[{\"loopId\":\"" + MASTER + "\",\"role\":\"MASTER\"}]}]}";
    static final String MASTER_JSON = "{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[{\"structureId\":\"s-9\",\"kind\":\"CASCADE\","
            + "\"role\":\"MASTER\",\"outputDrives\":\"SLAVE_SP\",\"partners\":[{\"loopId\":\"" + SLAVE + "\",\"role\":\"SLAVE\"}]}]}";

    static ObjectNode request(boolean withStructures) {
        ObjectNode o = EvaluationRequestTest.valid();
        if (!withStructures) return o;
        org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode a = o.putArray("structures");
        a.addObject().put("loop_id", SLAVE).put("from_ms", FROM - 1).putNull("to_ms").put("structure", SLAVE_JSON);
        a.addObject().put("loop_id", MASTER).put("from_ms", FROM - 1).putNull("to_ms").put("structure", MASTER_JSON);
        o.putArray("context_loops").addObject().put("loop_id", MASTER).put("loop_type", "TIC").put("iotdb_device", "root.other.TIC_100")
                .put("site", "hdpe").putNull("asset_uuid").put("grid_seconds", 10);
        return o;
    }

    static List<CplmNormalizedSample> series(String loop, boolean slave) {
        List<CplmNormalizedSample> out = new ArrayList<>();
        int k = 0;
        for (long ts = FROM; ts < TO; ts += 10_000L, k++) {
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.loopId = loop;
            s.loopType = slave ? "FLOW" : "TEMPERATURE";
            s.eventTsMs = ts;
            s.ingestTsMs = ts;
            boolean open = slave && ts >= FROM + 3 * 3_600_000L && ts < FROM + 4 * 3_600_000L;
            s.sp = slave ? 50 + 5 * Math.sin(k / 90.0) : 80;
            s.pv = s.sp + 0.3 * Math.sin(k * 1.7);
            s.op = 40 + 3 * Math.sin(k / 70.0);
            s.mode = slave ? (open ? "AUT" : "CAS") : "AUT";
            s.quality = "GOOD";
            s.isValid = true;
            out.add(s);
        }
        return out;
    }

    /** The fake historian: the master's rows on its context device, the slave's on any other. */
    static final class Rows implements EvaluationSources.Historian {
        final List<String> reads = new ArrayList<>();

        @Override
        public List<CplmNormalizedSample> read(String device, String loopId, String loopType, long fromMs, long toMs, long maxRows) {
            reads.add(device + "|" + loopId);
            return series(loopId, SLAVE.equals(loopId));
        }
    }

    @Test
    public void theRequestCarriesStructuresAndContextLoops() {
        EvaluationRequest r = EvaluationRequest.parse(request(true).toString());
        assertNull(r.rejection);
        assertTrue(r.structures.lists(SLAVE) && r.structures.lists(MASTER));
        assertEquals("root.other.TIC_100", r.contextLoops.get(MASTER).iotdbDevice);
        assertEquals(10, r.contextLoops.get(MASTER).gridSeconds);
        ObjectNode bad = request(false);
        bad.putArray("structures").addObject().put("from_ms", 1);
        assertTrue(EvaluationRequest.parse(bad.toString()).rejection.startsWith("INVALID_REQUEST: "));
        assertTrue(EvaluationRequest.parse(request(false).toString()).structures.isEmpty());
    }

    @Test
    public void aCascadeMembersWindowGetsThePartnersDataAndState() throws Exception {
        CplmDynamicsParameterSetSupport.Lookup lookup = CplmParameterUpdateReader.lookupFrom(Collections.<String>emptyList());
        OnDemandEvaluationFunction.Settings settings = new OnDemandEvaluationFunction.Settings("root.hdpe.cpm", 900_000L, 60_000L, 200_000L, 12);
        Rows historian = new Rows();

        EvaluationRequest plain = EvaluationRequest.parse(request(false).toString());
        assertNull("no structures, no context, no partner read", OnDemandPairs.context(plain, lookup, historian, settings));
        assertTrue(historian.reads.isEmpty());

        EvaluationRequest r = EvaluationRequest.parse(request(true).toString());
        PairContext pc = OnDemandPairs.context(r, lookup, historian, settings);
        assertEquals("the partner is read from its context device", Collections.singletonList("root.other.TIC_100|" + MASTER), historian.reads);
        OnDemandEvaluator.Outcome with = OnDemandEvaluator.evaluate(r, series(SLAVE, true), lookup, 12, "root.hdpe.cpm.FIC_101", TO + 1, null, pc);
        JsonNode c = M.readTree(with.resultJson).path("cascade");
        assertTrue("the pair record: " + with.resultJson.length(), c.isObject());
        assertEquals("SLAVE", c.path("role").asText());
        assertEquals(MASTER, c.path("partner_loop_id").asText());
        assertTrue("the AUT hour is open time", c.path("state_shares").path("OPEN").asDouble()
                + c.path("state_shares").path("OPEN_SLAVE_MANUAL").asDouble() > 0);
        assertTrue("state segments for the inspector", c.path("state_segments").size() >= 3);

        // without the context: exactly the result of the old entry point
        OnDemandEvaluator.Outcome old = OnDemandEvaluator.evaluate(plain, series(SLAVE, true), lookup, 12, "root.hdpe.cpm.FIC_101", TO + 1);
        OnDemandEvaluator.Outcome none = OnDemandEvaluator.evaluate(plain, series(SLAVE, true), lookup, 12, "root.hdpe.cpm.FIC_101", TO + 1, null, null);
        assertEquals(strip(old.resultJson), strip(none.resultJson));
        assertFalse(M.readTree(old.resultJson).has("cascade"));
    }

    static JsonNode strip(String json) throws Exception {
        ObjectNode n = (ObjectNode) M.readTree(json);
        for (String f : new String[]{"computed_at", "computedAt", "sourceCommit", "jarSha256", "source_commit", "jar_sha256"}) n.remove(f);
        return n;
    }
}
