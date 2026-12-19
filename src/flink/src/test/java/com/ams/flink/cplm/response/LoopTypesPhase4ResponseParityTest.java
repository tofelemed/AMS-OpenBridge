package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.backfill.RecalcPlan;
import com.ams.flink.cplm.backfill.RecalcResponse;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Base64;
import java.util.Collections;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * CHG-346 (loop types Phase 4, item 4.3): the recalculation's System Response replay with the cascade partner's samples
 * gives the live Response job's events (fan-out + keyed operator, CascadeResponseLiveTest) - the master's outer events
 * against the slave SP, the slave's inner events with both modes - record for record but for the lineage. Without the
 * partner (the Phase 3 bounded path) the master gets no outer event; a standalone loop is unchanged by the new overload.
 */
public class LoopTypesPhase4ResponseParityTest {
    private static final ObjectMapper M = new ObjectMapper();
    static final String MASTER = CascadeResponseLiveTest.MASTER, SLAVE = CascadeResponseLiveTest.SLAVE;
    static final long HOUR = 3_600_000L, DAY = 24 * HOUR;

    static LoopSim.Pair pair() {
        return CascadeResponseLiveTest.members(LoopSim.cascade(MASTER, SLAVE, 2 * 3600, 1800, t -> t < 5400 ? "CAS" : "AUT", t -> "AUT"));
    }

    /** A plan whose event range covers the simulation: [first mark - 24 h, last mark] around T0 .. T0 + 2 h. */
    static RecalcPlan plan() {
        String loops = "[{\"loop_id\":\"" + MASTER + "\",\"site\":\"hdpe\",\"loop_type\":\"TIC\",\"iotdb_device\":\"root.hdpe.cpm.TIC1\"},"
                + "{\"loop_id\":\"" + SLAVE + "\",\"site\":\"hdpe\",\"loop_type\":\"FIC\",\"iotdb_device\":\"root.hdpe.cpm.FIC1\"}]";
        long firstMark = LoopSim.T0_MS + 15 * 60_000L;
        String args = "--analysis-run-id run-p4 --loops-b64 " + Base64.getEncoder().encodeToString(loops.getBytes(StandardCharsets.UTF_8))
                + " --read-from-ms " + (firstMark - DAY - 45 * 60_000L) + " --first-mark-ms " + firstMark
                + " --last-mark-ms " + (LoopSim.T0_MS + 3 * HOUR) + " --g12-fit-budget-ms 600000";
        return RecalcPlan.fromArgs(ParameterTool.fromArgs(args.split(" ")), Collections.emptyMap());
    }

    /** The partner's samples as the live fan-out delivers them: copies keyed to the loop, the partner's structure on. */
    static List<CplmNormalizedSample> copies(List<CplmNormalizedSample> partner, String to) {
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (CplmNormalizedSample s : partner) out.add(s.peerCopy(to));
        return out;
    }

    static List<JsonNode> bounded(String loopId, List<CplmNormalizedSample> own, List<CplmNormalizedSample> partner) throws Exception {
        List<String> sink = new ArrayList<>();
        RecalcResponse.replay(plan(), loopId, Collections.<CplmNormalizedSample>emptyList(), own, partner, null, sink::add,
                (event, result, emitted) -> { });
        List<JsonNode> out = new ArrayList<>();
        for (String j : sink) out.add(M.readTree(j));
        return out;
    }

    /** The lineage, the build identity, the wall-clock fit time and emitted_at_ms (the bounded replay's is the closing sample's time, by design: BoundedResponseReplay). */
    static JsonNode strip(JsonNode n) {
        ObjectNode c = n.deepCopy();
        for (String f : new String[]{"purpose", "analysis_run_id", "emitted_at_ms", "sourceCommit", "jarSha256", "source_commit", "jar_sha256"}) c.remove(f);
        JsonNode d = c.path("subgates").path("D").path("outputs");
        if (d.isObject()) ((ObjectNode) d).remove("fit_ms");
        return c;
    }

    static void assertSame(String what, List<JsonNode> live, List<JsonNode> bounded) {
        assertEquals(what + ": events", live.size(), bounded.size());
        for (int i = 0; i < live.size(); i++) assertEquals(what + " event " + i, strip(live.get(i)), strip(bounded.get(i)));
    }

    @Test
    public void theMastersRecalculatedOuterEventsEqualTheLiveOnes() throws Exception {
        CascadeResponseLiveTest.Out live = CascadeResponseLiveTest.run(pair().interleaved());
        List<JsonNode> liveMaster = live.of(MASTER);
        assertFalse("the scenario has outer events", liveMaster.isEmpty());
        for (JsonNode r : liveMaster) assertEquals("SLAVE_SP_TO_PV", r.path("path_id").asText());

        LoopSim.Pair p = pair();
        List<JsonNode> master = bounded(MASTER, p.master, copies(p.slave, MASTER));
        assertSame("master", liveMaster, master);
        for (JsonNode r : master) assertEquals("BACKFILL", r.path("purpose").asText());

        LoopSim.Pair q = pair();
        assertSame("slave", live.of(SLAVE), bounded(SLAVE, q.slave, copies(q.master, SLAVE)));

        // the Phase 3 bounded path (no partner): the master's events are not the live ones
        LoopSim.Pair alone = pair();
        List<JsonNode> without = bounded(MASTER, alone.master, Collections.<CplmNormalizedSample>emptyList());
        boolean differs = without.size() != liveMaster.size();
        for (int i = 0; !differs && i < without.size(); i++) differs = !strip(without.get(i)).equals(strip(liveMaster.get(i)));
        assertTrue("without the partner the master's events differ from live", differs);
    }

    /** A standalone loop: the overload with no partner equals the old replay, record for record. */
    @Test
    public void aStandaloneLoopIsUnchanged() throws Exception {
        List<String> before = new ArrayList<>(), after = new ArrayList<>();
        RecalcResponse.replay(plan(), "FIC9", Collections.<CplmNormalizedSample>emptyList(), LoopSim.standalone("FIC9", 2 * 3600), null,
                before::add, (e, r, x) -> { });
        RecalcResponse.replay(plan(), "FIC9", Collections.<CplmNormalizedSample>emptyList(), LoopSim.standalone("FIC9", 2 * 3600),
                Collections.<CplmNormalizedSample>emptyList(), null, after::add, (e, r, x) -> { });
        assertTrue("the scenario closes events", before.size() >= 2);
        assertEquals(before.size(), after.size());
        for (int i = 0; i < before.size(); i++) assertEquals(strip(M.readTree(before.get(i))), strip(M.readTree(after.get(i))));
    }
}
