package com.ams.flink.cplm.config;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * F2 fix (v2.10.1, design task-F2.1 §3.2 F1-F5): a deployed version stays applied across Flink starts. A fresh job reads
 * the compacted gate-config topic, where only a version's APPLY may be left: the APPLY carries the signed bundle, so it
 * is validated and applied on its own (F1); a bundle approved under another catalogue is judged on its content against
 * the running catalogue (F3); the active list does not depend on the read order and a re-delivery changes nothing (F2);
 * a refused version holds its slot (F4).
 */
public class BundleRestartTest {
    private static final String SITE = "MARUN";
    private static final String CAT = PropertyCatalogue.current().catalogueHash();
    private static final String ACTIVE = BundleBroadcastHandler.KEY_ACTIVE + "LOOP:" + SITE + "/FIC-101";
    private TestBundles.MapBroadcastState state;

    @Before
    public void reset() {
        state = new TestBundles.MapBroadcastState();
        ConfigRejections.reset();
    }

    private static ObjectNode loopBundle(ObjectNode loopContent, String changeClass, String catalogueHash) {
        return TestBundles.bundle(SITE, "LOOP", "FIC-101", "FLOW_FAST_SELF_REG", changeClass,
                TestBundles.layers(SITE, "LOOP", "FLOW_FAST_SELF_REG", null, null, loopContent), catalogueHash);
    }

    private JsonNode send(ObjectNode bundle, String phase, String deploymentId, long effectiveFromMs) throws Exception {
        List<String> out = BundleBroadcastHandler.handle(TestBundles.message(bundle, phase, deploymentId, effectiveFromMs, TestBundles.KEY),
                state, TestBundles.SHORT, TestBundles.KEY);
        assertEquals(1, out.size());
        return TestBundles.M.readTree(out.get(0));
    }

    private JsonNode active() throws Exception {
        String json = state.get(ACTIVE);
        return json == null ? TestBundles.M.createArrayNode() : TestBundles.M.readTree(json);
    }

    private EffectiveBundleSelector.Selected select(TestBundles.MapBroadcastState s, long at) throws Exception {
        return EffectiveBundleSelector.select(s, SITE, "FIC-101", "FLOW_FAST_SELF_REG", at, new HashMap<>());
    }

    @Test
    public void applyWithoutAPrepareValidatesTheCarriedBundleAndApplies() throws Exception {
        ObjectNode b = loopBundle(TestBundles.content("G4.activity_warn_ratio", 4.5), "POLICY", CAT);
        String hash = b.get("hash").asText();
        JsonNode ack = send(b, "APPLY", "dep-1", 1_000L);
        assertEquals(ack.toString(), "ACK", ack.get("record_kind").asText());
        assertEquals("APPLY", ack.get("phase").asText());
        assertEquals("dep-1", ack.get("deployment_id").asText());
        assertEquals(hash, ack.get("bundle_hash").asText());
        TestBundles.MapBroadcastState viaPrepare = new TestBundles.MapBroadcastState();
        BundleBroadcastHandler.handle(TestBundles.message(b, "PREPARE", "dep-1", 1_000L, TestBundles.KEY), viaPrepare, TestBundles.SHORT, TestBundles.KEY);
        assertEquals("the content is stored exactly as a PREPARE stores it",
                viaPrepare.get(BundleBroadcastHandler.KEY_PREPARED + hash), state.get(BundleBroadcastHandler.KEY_PREPARED + hash));
        JsonNode list = active();
        assertEquals(1, list.size());
        assertEquals("dep-1", list.get(0).get("deployment_id").asText());
        assertEquals(1_000L, list.get(0).get("effective_from_ms").asLong());
        assertFalse(list.get(0).path("rejected").asBoolean(false));
        assertEquals(hash, select(state, 2_000L).bundle.hash);
        assertEquals(0, ConfigRejections.total());
    }

    @Test
    public void applyWithoutAPrepareOfAnInvalidBundleIsRefusedAndHoldsItsSlot() throws Exception {
        ObjectNode bad = loopBundle(TestBundles.content("G4.activity_warn_ratio", -1.0), "STATE_BOUNDARY", CAT);
        String hash = bad.get("hash").asText();
        JsonNode nack = send(bad, "APPLY", "dep-2", 2_000L);
        assertEquals("NACK", nack.get("record_kind").asText());
        assertEquals("APPLY", nack.get("phase").asText());
        assertTrue(nack.get("reason").asText(), nack.get("reason").asText().contains("OUT_OF_BOUNDS: 'G4.activity_warn_ratio'"));
        assertFalse("no content is stored", state.contains(BundleBroadcastHandler.KEY_PREPARED + hash));
        JsonNode list = active();
        assertEquals(1, list.size());
        assertTrue(list.get(0).path("rejected").asBoolean(false));
        assertEquals("dep-2", list.get(0).get("deployment_id").asText());
        assertEquals(hash, list.get(0).get("hash").asText());
        assertEquals(2_000L, list.get(0).get("effective_from_ms").asLong());
        assertEquals("a refused STATE_BOUNDARY version opens no epoch", 0, list.get(0).get("epoch").asInt());
        assertEquals(0, BundleBroadcastHandler.currentEpoch(state));
        assertEquals(1, ConfigRejections.total("REJECTED"));

        String before = state.get(ACTIVE);
        assertEquals("NACK", send(bad, "APPLY", "dep-2", 2_000L).get("record_kind").asText());
        assertEquals("a re-delivered refusal changes nothing", before, state.get(ACTIVE));
    }

    @Test
    public void aChangedCatalogueWithAStillValidBundleIsAccepted() throws Exception {
        ObjectNode stale = loopBundle(TestBundles.content("G4.activity_warn_ratio", 4.5), "POLICY", "0000stale");
        String hash = stale.get("hash").asText();
        JsonNode prepared = send(stale, "PREPARE", "dep-3", 1_000L);
        assertEquals(prepared.toString(), "ACK", prepared.get("record_kind").asText());
        assertEquals(1, ConfigRejections.revalidated());

        state = new TestBundles.MapBroadcastState();                       // a fresh worker: the PREPARE was compacted away
        JsonNode applied = send(stale, "APPLY", "dep-3", 1_000L);
        assertEquals(applied.toString(), "ACK", applied.get("record_kind").asText());
        assertEquals(2, ConfigRejections.revalidated());
        assertTrue(state.contains(BundleBroadcastHandler.KEY_PREPARED + hash));
        assertEquals(hash, select(state, 1_000L).bundle.hash);
        assertEquals("an accepted revalidation is not counted as a rejection", 0, ConfigRejections.total());
    }

    @Test
    public void aChangedCatalogueWithAnInvalidBundleIsRefusedNamingBoth() throws Exception {
        ObjectNode stale = loopBundle(TestBundles.content("G4.activity_warn_ratioX", 4.5), "POLICY", "0000stale");
        String prefix = "CATALOGUE_CHANGED: approved under catalogue 0000stale, this build carries " + CAT.substring(0, 12);
        String reason = send(stale, "PREPARE", "dep-4", 1_000L).get("reason").asText();
        assertTrue(reason, reason.startsWith(prefix));
        assertTrue(reason, reason.contains("UNKNOWN_PROPERTY: 'G4.activity_warn_ratioX'"));

        JsonNode applyOnly = send(stale, "APPLY", "dep-4", 1_000L);
        assertEquals("NACK", applyOnly.get("record_kind").asText());
        assertTrue(applyOnly.get("reason").asText(), applyOnly.get("reason").asText().startsWith(prefix));
        assertTrue(active().get(0).path("rejected").asBoolean(false));
        assertEquals(0, ConfigRejections.revalidated());
        assertEquals("a real refusal stays a rejection", 2, ConfigRejections.total("REJECTED"));
    }

    @Test
    public void reApplyingTheSameDeploymentChangesNothing() throws Exception {
        ObjectNode boundary = loopBundle(TestBundles.content("G2.stability_band_span_fraction", 0.02), "STATE_BOUNDARY", CAT);
        assertEquals("ACK", send(boundary, "PREPARE", "dep-5", 5_000L).get("record_kind").asText());
        assertEquals("ACK", send(boundary, "APPLY", "dep-5", 5_000L).get("record_kind").asText());
        assertEquals(1, BundleBroadcastHandler.currentEpoch(state));
        String list = state.get(ACTIVE);

        JsonNode again = send(boundary, "APPLY", "dep-5", 5_000L);
        assertEquals("ACK", again.get("record_kind").asText());
        assertEquals("a re-delivered APPLY opens no epoch", 1, BundleBroadcastHandler.currentEpoch(state));
        assertEquals("and does not move in the list", list, state.get(ACTIVE));
    }

    /**
     * The lab layout (design §2, cases 2a and 2b): six APPLY-only versions of one loop, their PREPAREs compacted away;
     * v10 and v12 carry the same content (one hash). Read in version order, and with the current version first and v10
     * last, the active list is the same: the four newest-effective versions, the current one selected.
     */
    @Test
    public void replayOrderDoesNotChangeTheActiveList() throws Exception {
        double[] ratio = {4.0, 4.1, 4.2, 4.3, 4.4, 4.3};                 // v7 .. v12; v12 repeats v10's content
        List<String> versions = new ArrayList<>();
        List<String> hashes = new ArrayList<>();
        for (int i = 0; i < ratio.length; i++) {
            ObjectNode b = loopBundle(TestBundles.content("G4.activity_warn_ratio", ratio[i]), "POLICY", CAT);
            b.put("bundle_id", "bundle-v" + (7 + i));                    // cplm-api gives every version its own bundle id
            hashes.add(b.get("hash").asText());
            versions.add(TestBundles.message(b, "APPLY", "dep-v" + (7 + i), 1_000L * (i + 1), TestBundles.KEY));
        }
        assertEquals(hashes.get(3), hashes.get(5));

        TestBundles.MapBroadcastState inOrder = replay(versions);
        TestBundles.MapBroadcastState reversed = replay(Arrays.asList(versions.get(5), versions.get(4), versions.get(0),
                versions.get(2), versions.get(1), versions.get(3)));
        JsonNode a = TestBundles.M.readTree(inOrder.get(ACTIVE));
        assertEquals(TestBundles.M.readTree(reversed.get(ACTIVE)), a);
        assertEquals(4, a.size());
        Set<String> deployments = new HashSet<>();
        for (JsonNode e : a) deployments.add(e.get("deployment_id").asText());
        assertEquals(new HashSet<>(Arrays.asList("dep-v9", "dep-v10", "dep-v11", "dep-v12")), deployments);
        for (TestBundles.MapBroadcastState s : Arrays.asList(inOrder, reversed)) {
            EffectiveBundleSelector.Selected now = select(s, 10_000L);
            assertEquals(6_000L, now.effectiveFromMs);
            assertEquals(hashes.get(5), now.bundle.hash);
            assertEquals(hashes.get(4), select(s, 5_500L).bundle.hash);
            assertEquals(4_000L, select(s, 4_500L).effectiveFromMs);
        }
    }

    /**
     * F5's helper over the broadcast state (GateConfigRestoreTest drives it through the real operator): a restored bundle
     * approved under another catalogue and invalid now is refused for every deployment that applied it, once; a still
     * valid one stays.
     */
    @Test
    public void aRestoredStateIsCheckedAgainUnderAChangedCatalogue() throws Exception {
        ObjectNode valid = loopBundle(TestBundles.content("G4.activity_warn_ratio", 4.5), "POLICY", "0000stale");
        ObjectNode invalid = loopBundle(TestBundles.content("G4.activity_warn_ratioX", 4.5), "POLICY", "0000stale");
        state.put(BundleBroadcastHandler.KEY_PREPARED + valid.get("hash").asText(), valid.toString());
        state.put(BundleBroadcastHandler.KEY_PREPARED + invalid.get("hash").asText(), invalid.toString());
        state.put(ACTIVE, TestBundles.M.createArrayNode().add(entry(valid, "dep-1", 1_000L))
                .add(entry(invalid, "dep-2", 2_000L)).add(entry(invalid, "dep-3", 3_000L)).toString());   // two deployments, one hash

        List<BundleBroadcastHandler.RestoredNack> nacks = BundleBroadcastHandler.recheckRestored(state, PropertyReaders.SHORT);
        Set<String> refused = new HashSet<>();
        for (BundleBroadcastHandler.RestoredNack n : nacks) {
            JsonNode r = TestBundles.M.readTree(n.record(TestBundles.SHORT));
            assertEquals("NACK", r.get("record_kind").asText());
            assertEquals("APPLY", r.get("phase").asText());
            assertEquals(invalid.get("hash").asText(), r.get("bundle_hash").asText());
            assertTrue(r.get("reason").asText(), r.get("reason").asText().startsWith("CATALOGUE_CHANGED: approved under catalogue 0000stale"));
            refused.add(r.get("deployment_id").asText());
        }
        assertEquals(new HashSet<>(Arrays.asList("dep-2", "dep-3")), refused);
        assertEquals(2, nacks.size());
        assertFalse(state.contains(BundleBroadcastHandler.KEY_PREPARED + invalid.get("hash").asText()));
        assertTrue(state.contains(BundleBroadcastHandler.KEY_PREPARED + valid.get("hash").asText()));
        JsonNode list = active();
        assertFalse(list.get(0).path("rejected").asBoolean(false));
        assertTrue(list.get(1).path("rejected").asBoolean(false) && list.get(2).path("rejected").asBoolean(false));
        assertEquals(valid.get("hash").asText(), select(state, 1_500L).bundle.hash);
        assertNull("the refused version holds its slot: nothing above it, the class pack", select(state, 10_000L).bundle);

        Map<String, String> after = new LinkedHashMap<>(state.map);
        assertTrue("a second check finds nothing more", BundleBroadcastHandler.recheckRestored(state, PropertyReaders.SHORT).isEmpty());
        assertEquals(after, state.map);
    }

    private static ObjectNode entry(ObjectNode bundle, String deploymentId, long effectiveFromMs) {
        ObjectNode e = TestBundles.M.createObjectNode();
        e.put("hash", bundle.get("hash").asText());
        e.put("bundle_id", bundle.get("bundle_id").asText());
        e.put("effective_from_ms", effectiveFromMs);
        e.put("epoch", 0);
        e.put("change_class", "POLICY");
        e.put("deployment_id", deploymentId);
        return e;
    }

    private static TestBundles.MapBroadcastState replay(List<String> messages) throws Exception {
        TestBundles.MapBroadcastState s = new TestBundles.MapBroadcastState();
        for (String m : messages) {
            List<String> out = BundleBroadcastHandler.handle(m, s, TestBundles.SHORT, TestBundles.KEY);
            assertEquals(1, out.size());
            assertEquals(out.get(0), "ACK", TestBundles.M.readTree(out.get(0)).get("record_kind").asText());
        }
        return s;
    }
}
