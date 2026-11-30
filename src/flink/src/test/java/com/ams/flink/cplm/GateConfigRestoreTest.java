package com.ams.flink.cplm;

import com.ams.flink.cplm.config.BackfillBundles;
import com.ams.flink.cplm.config.BundleBroadcastHandler;
import com.ams.flink.cplm.config.PropertyReaders;
import com.ams.flink.cplm.identity.ProfileHash;
import org.apache.flink.api.common.state.BroadcastState;
import org.apache.flink.runtime.checkpoint.OperatorSubtaskState;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.operators.co.CoBroadcastWithNonKeyedOperator;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.BroadcastOperatorTestHarness;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Collection;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * F2 fix (v2.10.1, design task-F2.1 §3.2 F5): Long and Fusion move by a savepoint, so their broadcast state is not re-read
 * from the topic. A restored bundle is checked again when it was approved under another catalogue than the running one:
 * still valid, it stays applied; invalid, its content is removed, its slot is marked refused and one APPLY NACK per
 * deployment leaves on the first element. Under the same catalogue (v2.10.0 to v2.10.1) a restore changes nothing.
 * Each savepoint here is the real operator's snapshot of a broadcast state written as the v2.10.0 build wrote it.
 */
public class GateConfigRestoreTest {
    private static final ObjectMapper M = new ObjectMapper();
    private static final String SITE = "hdpe";
    private static final String LOOP = "FIC-101";
    private static final String PROFILE = "FLOW_FAST_SELF_REG";
    private static final String STALE = "0000stale";                   // the catalogue an older build approved the bundle under
    private static final String LOOP_SCOPE = BundleBroadcastHandler.KEY_ACTIVE + "LOOP:" + SITE + "/" + LOOP;
    private static final String SITE_SCOPE = BundleBroadcastHandler.KEY_ACTIVE + "SITE:" + SITE;

    private static BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> start(OperatorSubtaskState restoreFrom)
            throws Exception {
        BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = new BroadcastOperatorTestHarness<>(
                new CoBroadcastWithNonKeyedOperator<>(
                        new CplmParameterSetBroadcastSupport.SampleProfileBroadcastFn(LivePathRig.cfg(PropertyReaders.LONG, SITE, BackfillBundles.KEY)),
                        Collections.singletonList(CplmParameterSetBroadcastSupport.PROFILE_STATE)),
                1, 1, 0);
        if (restoreFrom != null) h.initializeState(restoreFrom);
        h.open();
        return h;
    }

    /** The operator's snapshot of a profile broadcast state holding exactly {@code entries}. */
    private static OperatorSubtaskState savepoint(Map<String, String> entries) throws Exception {
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = start(null)) {
            BroadcastState<String, String> s = h.getBroadcastState(CplmParameterSetBroadcastSupport.PROFILE_STATE);
            for (Map.Entry<String, String> e : entries.entrySet()) s.put(e.getKey(), e.getValue());
            return h.snapshot(1L, 1L);
        }
    }

    /** One active-list entry exactly as v2.10.0 wrote it (no "rejected" field). */
    private static ObjectNode entry(ObjectNode bundle, String deploymentId, long effectiveFromMs, int epoch) {
        ObjectNode e = M.createObjectNode();
        e.put("hash", bundle.get("hash").asText());
        e.put("bundle_id", bundle.get("bundle_id").asText());
        e.put("effective_from_ms", effectiveFromMs);
        e.put("epoch", epoch);
        e.put("change_class", bundle.get("change_class").asText());
        e.put("deployment_id", deploymentId);
        return e;
    }

    private static String list(ObjectNode... entries) {
        ArrayNode a = M.createArrayNode();
        for (ObjectNode e : entries) a.add(e);
        return a.toString();
    }

    private static String prepared(ObjectNode bundle) {
        return BundleBroadcastHandler.KEY_PREPARED + bundle.get("hash").asText();
    }

    /** The catalogue the bundle was approved under; it is not part of the content hash. */
    private static ObjectNode approvedUnder(ObjectNode bundle, String catalogueHash) {
        ((ObjectNode) bundle.get("requires")).put("catalogue_hash", catalogueHash);
        return bundle;
    }

    private static CplmLoopDynamicsProfile stamp(BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h, long ts)
            throws Exception {
        ObjectNode n = M.createObjectNode();
        n.put("loop_id", LOOP);
        n.put("event_ts_ms", ts);
        n.put("pv", 50.0);
        n.put("sp", 50.0);
        n.put("op", 40.0);
        n.put("mode", "AUTO");
        n.put("quality", "GOOD");
        n.put("loop_type", "FLOW");
        n.put("site", SITE);
        h.processElement(CplmNormalizedSample.fromJson(n.toString()), ts);
        List<CplmNormalizedSample> out = LivePathRig.drain(h);
        assertEquals(1, out.size());
        return out.get(0).resolvedProfile;
    }

    private static List<JsonNode> acks(BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h) throws Exception {
        List<JsonNode> out = new ArrayList<>();
        Collection<StreamRecord<String>> side = h.getSideOutput(CplmParameterSetBroadcastSupport.ACKS);
        if (side != null) for (StreamRecord<String> r : side) out.add(M.readTree(r.getValue()));
        return out;
    }

    private static Map<String, String> stateOf(BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h) throws Exception {
        Map<String, String> m = new TreeMap<>();
        for (Map.Entry<String, String> e : h.getBroadcastState(CplmParameterSetBroadcastSupport.PROFILE_STATE).entries()) m.put(e.getKey(), e.getValue());
        return m;
    }

    @Test
    public void aRestoredBundleStillValidUnderANewCatalogueStaysApplied() throws Exception {
        ObjectNode own = approvedUnder(BackfillBundles.loopBundle(SITE, LOOP, PROFILE, "G4.activity_warn_ratio", 4.5), STALE);
        Map<String, String> saved = new HashMap<>();
        saved.put(prepared(own), own.toString());
        saved.put(LOOP_SCOPE, list(entry(own, "dep-own", 1_000L, 0)));
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = start(savepoint(saved))) {
            CplmLoopDynamicsProfile p = stamp(h, 10_000L);
            assertEquals(BackfillBundles.hash(own), p.bundleHash);
            assertEquals(4.5, p.g4ActivityWarnRatio, 0.0);
            assertTrue(acks(h).isEmpty());
            assertEquals(new TreeMap<>(saved), stateOf(h));
        }
    }

    @Test
    public void aRestoredBundleInvalidUnderANewCatalogueIsRejectedAndNacked() throws Exception {
        ObjectNode plant = BackfillBundles.siteBundle(SITE, "G4.activity_warn_ratio", 5.0);
        // approved by an older build whose catalogue had this setting; the running catalogue does not
        ObjectNode own = approvedUnder(BackfillBundles.loopBundle(SITE, LOOP, PROFILE, "G4.activity_warn_ratioX", 4.5), STALE);
        Map<String, String> saved = new HashMap<>();
        saved.put(prepared(plant), plant.toString());
        saved.put(SITE_SCOPE, list(entry(plant, "dep-site", 500L, 0)));
        saved.put(prepared(own), own.toString());
        saved.put(LOOP_SCOPE, list(entry(own, "dep-own", 1_000L, 0)));
        OperatorSubtaskState snapshot = savepoint(saved);
        OperatorSubtaskState later;
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = start(snapshot)) {
            assertTrue("nothing leaves before the operator can emit", acks(h).isEmpty());
            assertEquals("the scope above governs", BackfillBundles.hash(plant), stamp(h, 10_000L).bundleHash);
            List<JsonNode> answers = acks(h);
            assertEquals(answers.toString(), 1, answers.size());
            JsonNode nack = answers.get(0);
            assertEquals("NACK", nack.get("record_kind").asText());
            assertEquals("APPLY", nack.get("phase").asText());
            assertEquals("dep-own", nack.get("deployment_id").asText());
            assertEquals(own.get("bundle_id").asText(), nack.get("bundle_id").asText());
            assertEquals(BackfillBundles.hash(own), nack.get("bundle_hash").asText());
            assertEquals(PropertyReaders.LONG, nack.get("job_name").asText());
            String reason = nack.get("reason").asText();
            assertTrue(reason, reason.startsWith("CATALOGUE_CHANGED: approved under catalogue " + STALE));
            assertTrue(reason, reason.contains("UNKNOWN_PROPERTY: 'G4.activity_warn_ratioX'"));

            stamp(h, 20_000L);
            assertEquals("one NACK per deployment, once", 1, acks(h).size());
            Map<String, String> now = stateOf(h);
            assertFalse(now.containsKey(prepared(own)));
            JsonNode slot = M.readTree(now.get(LOOP_SCOPE));
            assertEquals(1, slot.size());
            assertTrue(slot.get(0).path("rejected").asBoolean(false));
            assertEquals("dep-own", slot.get(0).get("deployment_id").asText());
            assertEquals(saved.get(SITE_SCOPE), now.get(SITE_SCOPE));
            assertEquals(saved.get(prepared(plant)), now.get(prepared(plant)));
            later = h.snapshot(2L, 2L);
        }
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = start(snapshot)) {
            h.processBroadcastElement("{\"calcInstanceId\":\"other-asset\",\"parameters\":[]}", 0L);    // a registry record comes first
            assertEquals("the NACK also leaves on a first control record", 1, acks(h).size());
        }
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = start(later)) {
            assertEquals(BackfillBundles.hash(plant), stamp(h, 30_000L).bundleHash);
            assertTrue("a later restore finds nothing more to refuse", acks(h).isEmpty());
        }
    }

    @Test
    public void aRestoreUnderTheSameCatalogueChangesNothing() throws Exception {
        ObjectNode first = BackfillBundles.loopBundle(SITE, LOOP, PROFILE, "G4.activity_warn_ratio", 4.5);
        ObjectNode boundary = BackfillBundles.loopBundle(SITE, LOOP, PROFILE, "G2.stability_band_span_fraction", 0.02);
        boundary.put("change_class", "STATE_BOUNDARY");
        Map<String, String> saved = new HashMap<>();
        saved.put(prepared(first), first.toString());
        saved.put(prepared(boundary), boundary.toString());
        saved.put(LOOP_SCOPE, list(entry(first, "dep-1", 1_000L, 0), entry(boundary, "dep-2", 2_000L, 1)));
        saved.put(BundleBroadcastHandler.KEY_EPOCH, "1");
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = start(savepoint(saved))) {
            CplmLoopDynamicsProfile p = stamp(h, 10_000L);
            assertEquals(BackfillBundles.hash(boundary), p.bundleHash);
            assertEquals(1, p.bundleEpoch);
            assertEquals(BackfillBundles.hash(first), stamp(h, 1_500L).bundleHash);
            assertTrue(acks(h).isEmpty());
            assertEquals("the restored state is the savepoint's, byte for byte", new TreeMap<>(saved), stateOf(h));
        }
    }

    @Test
    public void aRestartWithNothingDeployedRunsOnTheClassPack() throws Exception {
        String fresh;
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = start(null)) {
            CplmLoopDynamicsProfile p = stamp(h, 10_000L);
            assertNull(p.bundleHash);
            fresh = ProfileHash.of(p);
            assertTrue(fresh, fresh.startsWith(ProfileHash.PREFIX));
            assertTrue(acks(h).isEmpty());
        }
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = start(savepoint(new HashMap<>()))) {
            CplmLoopDynamicsProfile p = stamp(h, 10_000L);
            assertNull(p.bundleHash);
            assertEquals(fresh, ProfileHash.of(p));
            assertTrue(acks(h).isEmpty());
            assertTrue(stateOf(h).isEmpty());
        }
    }
}
