package com.ams.flink.cplm;

import org.apache.flink.api.common.state.BroadcastState;
import org.apache.flink.api.common.state.ReadOnlyBroadcastState;
import org.apache.flink.streaming.api.datastream.BroadcastStream;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.streaming.api.functions.co.BroadcastProcessFunction;
import org.apache.flink.util.Collector;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * v2.5 Task 2F.1 (R09): the peer sample side-input of the long job. The registry broadcasts each
 * loop's peers on {@code cplm.loop.evidence} (the same control-plane envelope the profiles ride);
 * this operator keeps the reverse index (peer -> loops that list it) and, for every sample, emits
 * the sample itself (stamped with its own configured peers) plus one copy per loop that lists the
 * sample's loop as a peer, tagged {@code peerOfLoopId}. Keying on that tag delivers a loop's own
 * samples and its peers' samples to the same keyed window, where G13 aligns them. Topology is
 * configuration: no sample-stream field decides who is a peer.
 */
public final class CplmPeerFanoutSupport {
    private static final ObjectMapper MAPPER = new ObjectMapper();
    static final String EVIDENCE_SUFFIX = ":" + CplmParameterSetBroadcastSupport.ATTR_LOOP_EVIDENCE;
    static final String STRUCTURE_SUFFIX = ":" + CplmLoopStructure.ATTR;

    private CplmPeerFanoutSupport() {}

    public static DataStream<CplmNormalizedSample> connectPeerFanout(DataStream<CplmNormalizedSample> samples, StreamExecutionEnvironment env, CplmJobConfig cfg) {
        return connectPeerFanout(samples, peerUpdates(env, cfg));
    }

    /**
     * The fan-out's control broadcast (the registry's peer lists). CHG-231: built on its own so the Long job creates it
     * before its backfill source - these control sources carry no uid, so their operator ids follow the order in which
     * sources are created, and a savepoint of the previous job must find them where they were.
     */
    public static BroadcastStream<String> peerUpdates(StreamExecutionEnvironment env, CplmJobConfig cfg) {
        return CplmParameterSetBroadcastSupport.buildParameterUpdateStream(env, cfg).broadcast(CplmParameterSetBroadcastSupport.PROFILE_STATE);
    }

    public static DataStream<CplmNormalizedSample> connectPeerFanout(DataStream<CplmNormalizedSample> samples, BroadcastStream<String> updates) {
        // the control stream marks itself idle (CplmParameterSetBroadcastSupport.controlWatermarks), so the
        // fan-out passes the samples' per-partition watermark through; the max-based re-assignment that used
        // to sit here was the 2026-09-27 late-drop defect in another place (see IngestPipelineWatermarkTest)
        return samples.connect(updates)
                .process(new PeerFanoutFn())
                .name("cplm-long-peer-fanout")
                .uid("cplm-long-peer-fanout");
    }

    /** The key a fanned-out sample lands under: the loop it is a peer of, else its own loop. */
    public static String windowKey(CplmNormalizedSample s) {
        return s.peerOfLoopId != null ? s.peerOfLoopId : s.loopId;
    }

    /** loop -> configured peers, parsed from every {@code <loop>:cplm.loop.evidence} entry of the broadcast state. */
    static Map<String, List<String>> peersByLoop(Iterable<Map.Entry<String, String>> entries) {
        Map<String, List<String>> out = new HashMap<>();
        for (Map.Entry<String, String> e : entries) {
            if (e.getKey() == null || !e.getKey().endsWith(EVIDENCE_SUFFIX)) continue;
            String loop = e.getKey().substring(0, e.getKey().length() - EVIDENCE_SUFFIX.length());
            List<String> peers = new ArrayList<>();
            try {
                JsonNode ev = MAPPER.readTree(e.getValue());
                for (JsonNode p : ev.path("peers")) {
                    String id = p.asText("").trim();
                    if (!id.isEmpty() && !id.equalsIgnoreCase(loop) && !peers.contains(id)) peers.add(id);
                }
            } catch (Exception ignored) {
                // malformed evidence never breaks the sample stream; the loop simply has no peers
            }
            out.put(loop, peers);
        }
        return out;
    }

    /**
     * CHG-232: the configured peers of one loop from a registry lookup - the bounded recalculation job reads the registry
     * once - parsed exactly as the live fan-out parses its broadcast state (empty when the loop has no evidence entry).
     */
    public static List<String> peersOf(String loopId, CplmDynamicsParameterSetSupport.Lookup lookup) {
        String json = loopId == null || lookup == null ? null : lookup.get(loopId + EVIDENCE_SUFFIX);
        if (json == null) return Collections.emptyList();
        Map<String, List<String>> parsed = peersByLoop(Collections.singletonMap(loopId + EVIDENCE_SUFFIX, json).entrySet());
        return parsed.getOrDefault(loopId, Collections.emptyList());
    }

    /**
     * CHG-271 (loop types Phase 2): loop -> its cascade partners, from every {@code <loop>:cplm.loop.structure} entry of the
     * broadcast state (the cascade memberships the registry confirmed). A loop with no structure has no entry, so a
     * standalone loop's fan-out is exactly as before.
     */
    static Map<String, List<String>> partnersByLoop(Iterable<Map.Entry<String, String>> entries) {
        Map<String, List<String>> out = new HashMap<>();
        for (Map.Entry<String, String> e : entries) {
            String k = e.getKey();
            if (k == null || !k.endsWith(STRUCTURE_SUFFIX)) continue;
            String loop = k.substring(0, k.length() - STRUCTURE_SUFFIX.length());
            CplmLoopStructure s = CplmLoopStructureParser.parse(loop, e.getValue(), null);
            CplmLoopStructure.Membership m = com.ams.flink.cplm.structure.PairEvaluator.cascadeMembership(s);
            String partner = com.ams.flink.cplm.structure.PairEvaluator.partnerOf(m);
            List<String> want = new ArrayList<>();
            if (partner != null && !partner.equalsIgnoreCase(loop)) want.add(partner);
            // CHG-359 (loop types Phase 5): a ratio slave gets its wild flow loop, a split-range controller its valve loops;
            // R02 H7 (CHG-405): the override actuator owner gets the other candidates
            for (String p : com.ams.flink.cplm.structure.TypeEvaluator.wantedPartners(loop, s)) {
                if (!p.equalsIgnoreCase(loop) && !want.contains(p)) want.add(p);
            }
            if (!want.isEmpty()) out.put(loop, want.size() == 1 ? Collections.singletonList(want.get(0)) : want);
        }
        return out;
    }

    /** CHG-271: the union of the G13 peers and the cascade partners, per loop (each id once, peers first). */
    static Map<String, List<String>> union(Map<String, List<String>> peers, Map<String, List<String>> partners) {
        if (partners.isEmpty()) return peers;
        Map<String, List<String>> out = new HashMap<>();
        for (Map.Entry<String, List<String>> e : peers.entrySet()) out.put(e.getKey(), new ArrayList<>(e.getValue()));
        for (Map.Entry<String, List<String>> e : partners.entrySet()) {
            List<String> l = out.computeIfAbsent(e.getKey(), k -> new ArrayList<>());
            for (String p : e.getValue()) if (!l.contains(p)) l.add(p);
        }
        return out;
    }

    /** peer -> loops that list it. */
    static Map<String, List<String>> reverse(Map<String, List<String>> peersByLoop) {
        Map<String, List<String>> out = new HashMap<>();
        for (Map.Entry<String, List<String>> e : peersByLoop.entrySet()) {
            for (String peer : e.getValue()) out.computeIfAbsent(peer, k -> new ArrayList<>()).add(e.getKey());
        }
        return out;
    }

    static final class PeerFanoutFn extends BroadcastProcessFunction<CplmNormalizedSample, String, CplmNormalizedSample> {
        private transient Map<String, List<String>> peersByLoop;
        private transient Map<String, List<String>> listedBy;
        private transient long revision;

        @Override
        public void processBroadcastElement(String value, Context ctx, Collector<CplmNormalizedSample> out) throws Exception {
            BroadcastState<String, String> state = ctx.getBroadcastState(CplmParameterSetBroadcastSupport.PROFILE_STATE);
            CplmParameterSetBroadcastSupport.applyUpdateToState(value, state);
            rebuild(state.entries());
        }

        private void rebuild(Iterable<Map.Entry<String, String>> entries) {
            peersByLoop = peersByLoop(entries);
            // CHG-271: a cascade partner's samples reach the loop's key too (the pair window needs both loops); the
            // configured peer list (G13) stays the peers only, so G13 sees no change
            listedBy = reverse(union(peersByLoop, partnersByLoop(entries)));
            revision++;
        }

        @Override
        public void processElement(CplmNormalizedSample sample, ReadOnlyContext ctx, Collector<CplmNormalizedSample> out) throws Exception {
            if (peersByLoop == null) {
                ReadOnlyBroadcastState<String, String> state = ctx.getBroadcastState(CplmParameterSetBroadcastSupport.PROFILE_STATE);
                rebuild(state.immutableEntries());
            }
            sample.peerOfLoopId = null;
            sample.configuredPeers = peersByLoop.getOrDefault(sample.loopId, Collections.emptyList());
            sample.relationshipRevision = revision;
            out.collect(sample);
            for (String loop : listedBy.getOrDefault(sample.loopId, Collections.emptyList())) {
                out.collect(sample.peerCopy(loop));
            }
        }
    }
}
