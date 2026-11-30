package com.ams.flink.cplm.config;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.Arrays;
import java.util.Iterator;
import java.util.List;
import java.util.Map;

/**
 * CHG-232 test support: a LOOP bundle built and signed exactly as cplm-api deploys it ({@link TestBundles}), its
 * PREPARE / APPLY control records for the live jobs, and the flat properties cplm-api hands the bounded recalculation
 * job for the same bundle ({@code BackfillRecalcPlanner.LiveBundleProperties}, ported line by line).
 */
public final class BackfillBundles {
    public static final String KEY = TestBundles.KEY;

    private BackfillBundles() {
    }

    /** A LOOP-scoped POLICY bundle for {@code loopId} whose own layer holds {@code loopValues} (property, value, ...). */
    public static ObjectNode loopBundle(String site, String loopId, String gateProfileId, Object... loopValues) {
        return TestBundles.bundle(site, "LOOP", loopId, gateProfileId, "POLICY",
                TestBundles.layers(site, "LOOP", gateProfileId, null, null, TestBundles.content(loopValues)),
                PropertyCatalogue.current().catalogueHash());
    }

    /** F2 fix test support: a SITE-scoped POLICY bundle whose SITE layer holds {@code siteValues} (property, value, ...). */
    public static ObjectNode siteBundle(String site, Object... siteValues) {
        return TestBundles.bundle(site, "SITE", site, null, "POLICY",
                TestBundles.layers(site, "SITE", null, TestBundles.content(siteValues), null, null),
                PropertyCatalogue.current().catalogueHash());
    }

    /** The PREPARE and APPLY records the control plane publishes on the gate-config topic. */
    public static List<String> deploy(ObjectNode bundle, String deploymentId, long effectiveFromMs) {
        return Arrays.asList(TestBundles.message(bundle, "PREPARE", deploymentId, effectiveFromMs, KEY),
                TestBundles.message(bundle, "APPLY", deploymentId, effectiveFromMs, KEY));
    }

    public static String hash(ObjectNode bundle) {
        return bundle.path("hash").asText();
    }

    /**
     * cplm-api's LiveBundleProperties: the SITE, PROFILE and LOOP layer contents in the bundle's layer order; a null or
     * RESET_TO_INHERITED value leaves the lower one; a key written again moves to the end (per field, the last write wins).
     */
    public static String liveProperties(ObjectNode bundle) {
        ObjectNode merged = TestBundles.M.createObjectNode();
        for (JsonNode layer : bundle.path("layers")) {
            String kind = layer.path("kind").asText("");
            if (!kind.equals("SITE") && !kind.equals("PROFILE") && !kind.equals("LOOP")) continue;
            Iterator<Map.Entry<String, JsonNode>> it = layer.path("content").fields();
            while (it.hasNext()) {
                Map.Entry<String, JsonNode> e = it.next();
                JsonNode v = e.getValue();
                if (v == null || v.isNull() || (v.isTextual() && GateConfigBundle.RESET_TO_INHERITED.equals(v.asText()))) continue;
                merged.remove(e.getKey());
                merged.set(e.getKey(), v.deepCopy());
            }
        }
        return merged.toString();
    }
}
