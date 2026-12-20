package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.operators.KeyedProcessOperator;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.KeyedOneInputStreamOperatorTestHarness;
import org.junit.Test;

import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.ConcurrentLinkedQueue;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * Loop types Phase 3, the parity rule (CHG-290..CHG-296): a loop that is not a confirmed cascade member gets byte-identical
 * System Response output - results (events, ids, run ids, hashes, metrics, models) and evidence - from the live operator and
 * from the bounded replay, whatever non-cascade structure it carries. The digests were recorded on the Phase 2 code
 * (3a2137b4) before any Phase 3 change; only the fit's wall-clock time (subgate D fit_ms) and the build identity are left out.
 */
public class LoopTypesPhase3ParityTest {
    private static final ObjectMapper M = new ObjectMapper();
    private static final String L1 = "FIC20401";
    private static final int SECONDS = 4 * 3600;

    /**
     * The G12 fit budget is wall-clock (20 s by default) and this scenario's fits take up to 15 s on a loaded build machine:
     * one run can censor a fit BUDGET_EXCEEDED where another does not (the first recording on 18 Dec did: 198 evidence
     * records instead of 204). Lifted out of reach, as RecalcPeerReuseTest does; below the budget it is not in the output.
     */
    static final String[] NO_FIT_BUDGET = {"--g12-fit-budget-ms", "600000"};

    /**
     * Recorded on 3a2137b4 (Phase 2 + H1) main code with this test, 18 Dec 2026 (7 results, 204 evidence records); the
     * Phase 3 code gives byte-identical records (dumps of both builds compared with -Dp3.dump, 18 Dec).
     */
    static final String LIVE_RESULTS_SHA256 = "74fbb103ea13abc45a13f99c7dd7d8ce972d1a39c3983d6c622861c90befc860";
    static final String LIVE_EVIDENCE_SHA256 = "33d381230ab8ee420bbc38959cb4b57ad39d44b3c32382a3b62066d3217fcfcb";
    static final String REPLAY_RESULTS_SHA256 = "45ce19af659070a8cda21d8a7fddb2986ce462dd3601052760de9ced3fd2473b";

    static final class Live {
        final List<String> results = new ArrayList<>(), evidence = new ArrayList<>();
    }

    static Live live(List<CplmNormalizedSample> samples) throws Exception {
        return live(samples, NO_FIT_BUDGET);
    }

    /** CHG-443: the live operator under the given job arguments. */
    static Live live(List<CplmNormalizedSample> samples, String[] args) throws Exception {
        KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, String> h = new KeyedOneInputStreamOperatorTestHarness<>(
                new KeyedProcessOperator<>(new CplmResponseAnalysisJob.ResponseProcessFunction(ResponseJobConfig.fromArgs(args), "LIVE", "")),
                s -> s.loopId, Types.STRING);
        h.setStateBackend(new HashMapStateBackend());
        h.open();
        for (CplmNormalizedSample s : samples) h.processElement(new StreamRecord<>(s, s.eventTsMs));
        Live out = new Live();
        out.results.addAll(h.extractOutputValues());
        ConcurrentLinkedQueue<StreamRecord<String>> side = h.getSideOutput(CplmResponseAnalysisJob.ResponseProcessFunction.EVIDENCE);
        if (side != null) for (StreamRecord<String> r : side) out.evidence.add(r.getValue());
        h.close();
        return out;
    }

    static List<String> replay(List<CplmNormalizedSample> samples) {
        return replay(samples, NO_FIT_BUDGET);
    }

    /** CHG-443: the bounded replay under the given job arguments. */
    static List<String> replay(List<CplmNormalizedSample> samples, String[] args) {
        BoundedResponseReplay r = new BoundedResponseReplay(ResponseJobConfig.fromArgs(args), "LIVE", "");
        List<String> out = new ArrayList<>();
        for (CplmNormalizedSample s : samples) for (BoundedResponseReplay.Event e : r.onSample(s)) out.add(e.result.toJson());
        return out;
    }

    static List<CplmNormalizedSample> withStructure(List<CplmNormalizedSample> in, CplmLoopStructure structure) {
        for (CplmNormalizedSample s : in) s.loopStructure = structure;
        return in;
    }

    /** Diagnostics: -Dp3.dump=<dir> writes the records (one per line) so two builds can be compared. */
    static void dump(String name, List<String> json) throws Exception {
        String dir = System.getProperty("p3.dump");
        if (dir == null) return;
        java.nio.file.Files.createDirectories(java.nio.file.Paths.get(dir));
        java.nio.file.Files.write(java.nio.file.Paths.get(dir, name + ".jsonl"), json, StandardCharsets.UTF_8);
    }

    /** SHA-256 over the records in order, without subgates.D.outputs.fit_ms and the build identity. */
    static String digest(List<String> json) throws Exception {
        MessageDigest md = MessageDigest.getInstance("SHA-256");
        for (String j : json) {
            JsonNode n = M.readTree(j);
            if (n.isObject()) {
                ObjectNode o = (ObjectNode) n;
                o.remove("sourceCommit");
                o.remove("jarSha256");
                o.remove("source_commit");
                o.remove("jar_sha256");
                JsonNode d = n.path("subgates").path("D").path("outputs");
                if (d.isObject()) ((ObjectNode) d).remove("fit_ms");
            }
            md.update(M.writeValueAsString(n).getBytes(StandardCharsets.UTF_8));
            md.update((byte) '\n');
        }
        StringBuilder sb = new StringBuilder();
        for (byte b : md.digest()) sb.append(String.format("%02x", b));
        return sb.toString();
    }

    static final String LINKS = "{\"peers\":[\"P1\"],\"links\":[{\"loopId\":\"P1\",\"relType\":\"PEER\",\"direction\":\"OUT\"}]}";
    static final String SPLIT = "{\"version\":1,\"normalMode\":null,\"memberships\":[{\"structureId\":\"11111111-1111-1111-1111-111111111111\","
            + "\"kind\":\"SPLIT_RANGE\",\"role\":\"VALVE_A\",\"outputDrives\":\"VALVE\",\"validFrom\":\"2026-12-01T00:00:00Z\","
            + "\"partners\":[{\"loopId\":\"PIC30320B\",\"role\":\"VALVE_B\"}]}]}";
    static final String RATIO = "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{\"structureId\":\"22222222-2222-2222-2222-222222222222\","
            + "\"kind\":\"RATIO\",\"role\":\"RATIO_SLAVE\",\"outputDrives\":\"VALVE\",\"validFrom\":\"2026-12-01T00:00:00Z\","
            + "\"partners\":[{\"loopId\":\"FIC20402\",\"role\":\"WILD_FLOW\"}]}]}";
    /** A cascade structure whose partner has the SAME role is not a pair (no partner of the other role): judged alone. */
    static final String HALF_CASCADE = "{\"version\":1,\"normalMode\":null,\"memberships\":[{\"structureId\":\"33333333-3333-3333-3333-333333333333\","
            + "\"kind\":\"CASCADE\",\"role\":\"SLAVE\",\"outputDrives\":\"VALVE\",\"validFrom\":\"2026-12-01T00:00:00Z\",\"partners\":[]}]}";

    @Test
    public void aStandaloneLoopIsFrozen() throws Exception {
        Live base = live(LoopSim.standalone(L1, SECONDS));
        String results = digest(base.results), evidence = digest(base.evidence), replay = digest(replay(LoopSim.standalone(L1, SECONDS)));
        dump("live-results", base.results);
        dump("live-evidence", base.evidence);
        System.out.println("PHASE3_PARITY results=" + base.results.size() + " evidence=" + base.evidence.size()
                + " live=" + results + " evidence=" + evidence + " replay=" + replay);
        assertTrue("the scenario closes events", base.results.size() >= 4);
        for (String j : base.results) assertFalse("no cascade object on a standalone loop", j.contains("\"cascade\""));
        assertEquals(LIVE_RESULTS_SHA256, results);
        assertEquals(LIVE_EVIDENCE_SHA256, evidence);
        assertEquals(REPLAY_RESULTS_SHA256, replay);
    }

    @Test
    public void aLoopInNoCascadeIsByteIdentical() throws Exception {
        String[][] variants = {{null, LINKS}, {SPLIT, null}, {RATIO, LINKS}, {HALF_CASCADE, null}};
        for (String[] v : variants) {
            CplmLoopStructure st = CplmLoopStructureParser.parse(L1, v[0], v[1]);
            Live l = live(withStructure(LoopSim.standalone(L1, SECONDS), st));
            // CHG-365 (loop types Phase 5): a ratio slave is now a judged Phase 5 role; with no ratio signals and the loop in AUT
            // its events are exactly today's plus the `structure` stamp, so the RATIO variant is compared without the stamp
            boolean phase5 = v[0] != null && v[0].contains("\"RATIO_SLAVE\"");
            List<String> results = phase5 ? TypeResponseSim.withoutStamp(l.results) : l.results;
            List<String> replayed = replay(withStructure(LoopSim.standalone(L1, SECONDS), st));
            assertEquals("live results, " + v[0], LIVE_RESULTS_SHA256, digest(results));
            assertEquals("live evidence, " + v[0], LIVE_EVIDENCE_SHA256, digest(l.evidence));
            assertEquals("replay, " + v[0], REPLAY_RESULTS_SHA256, digest(phase5 ? TypeResponseSim.withoutStamp(replayed) : replayed));
        }
    }
}
