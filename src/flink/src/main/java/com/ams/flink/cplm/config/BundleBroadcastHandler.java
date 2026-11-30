package com.ams.flink.cplm.config;

import org.apache.flink.api.common.state.BroadcastState;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.List;
import java.util.Map;

/**
 * v2.5 Task 3C.1 (spec v6 §5.6, R17; NR-052): the bundle half of the profile broadcast function.
 * Operates on the operator-owned, checkpointed broadcast state - no static map - so a restore from
 * a savepoint reproduces exactly the bundles that were prepared and active.
 *
 * <ul>
 *   <li>PREPARE: the signature must verify with the worker's key (else NACK UNSIGNED); the bundle
 *       is validated locally ({@link GateConfigBundle#validate}) and stored under
 *       {@code gate-config:prepared:<hash>} - ACK, or NACK naming every reason.</li>
 *   <li>APPLY: a prepared hash is applied; a STATE_BOUNDARY bundle allocates a new epoch; the bundle
 *       joins the scope's active list with its effective-from event time - {@link EffectiveBundleSelector}
 *       picks by that time, so results are never mixed.</li>
 *   <li>A record that does not parse is a NACK PARSE_ERROR (and a counter), never a silent skip.</li>
 * </ul>
 * F2 fix (v2.10.1): a deployed version stays applied across Flink starts. A fresh job reads the compacted topic, where
 * only a version's APPLY may be left. An APPLY whose PREPARE this worker never saw is validated from the signed bundle it
 * carries, then applied; refused, it holds its slot ({@code "rejected": true}, no content), so the scope above governs
 * from its effective time. The active list is keyed by deployment and kept in effective-time order, so the read order
 * never matters and a re-delivered APPLY changes nothing. A restored state is checked again ({@link #recheckRestored}).
 */
public final class BundleBroadcastHandler {
    public static final String RECORD_KIND = "GATE_CONFIG_BUNDLE";
    public static final String KEY_PREPARED = "gate-config:prepared:";
    public static final String KEY_ACTIVE = "gate-config:active:";
    public static final String KEY_EPOCH = "gate-config:epoch";
    static final int ACTIVE_HISTORY = 4;
    private static final ObjectMapper MAPPER = new ObjectMapper();
    /** Effective time, then identity: one order for every read order and every subtask. */
    private static final Comparator<JsonNode> BY_EFFECTIVE_TIME =
            Comparator.<JsonNode>comparingLong(e -> e.path("effective_from_ms").asLong(0L)).thenComparing(BundleBroadcastHandler::entryIdentity);

    private BundleBroadcastHandler() {}

    public static boolean isBundleRecord(JsonNode root) {
        return root != null && root.isObject() && RECORD_KIND.equals(root.path("record_kind").asText(""));
    }

    /**
     * Handles one control-plane message; returns the ACK / NACK records to emit (one, or none for a
     * record that is not a bundle at all).
     */
    public static List<String> handle(String json, BroadcastState<String, String> state, ConfigAck.WorkerIdentity id, String hmacKey) throws Exception {
        List<String> out = new ArrayList<>();
        JsonNode root;
        try {
            root = MAPPER.readTree(json);
        } catch (Exception e) {
            ConfigRejections.count("PARSE_ERROR");
            out.add(ConfigAck.nack(id, "", "", "PREPARE", "", "PARSE_ERROR: " + e.getMessage()));
            return out;
        }
        if (!isBundleRecord(root)) return out;
        String phase = root.path("phase").asText("PREPARE");
        String deploymentId = root.path("deployment_id").asText("");
        String bundleId = root.path("bundle_id").asText("");
        String hash = root.path("hash").asText("");
        GateConfigBundle b;
        try {
            b = GateConfigBundle.parse(root);
        } catch (Exception e) {
            ConfigRejections.count("PARSE_ERROR");
            out.add(ConfigAck.nack(id, deploymentId, bundleId, phase, hash, "PARSE_ERROR: " + e.getMessage()));
            return out;
        }
        String unsigned = verify(root, hmacKey);
        if (unsigned != null) {
            ConfigRejections.count("UNSIGNED");
            out.add(ConfigAck.nack(id, deploymentId, bundleId, phase, b.hash, unsigned));
            return out;
        }
        if ("PREPARE".equals(phase)) {
            List<String> reasons = b.validate(id.jobName);
            if (!reasons.isEmpty()) {
                ConfigRejections.count("REJECTED");
                out.add(ConfigAck.nack(id, deploymentId, bundleId, phase, b.hash, String.join("; ", reasons)));
                return out;
            }
            state.put(KEY_PREPARED + b.hash, root.get("bundle").toString());
            out.add(ConfigAck.ack(id, deploymentId, bundleId, phase, b.hash));
            return out;
        }
        if ("APPLY".equals(phase)) {
            if (!state.contains(KEY_PREPARED + b.hash)) {          // F2 fix (F1): its PREPARE was compacted away, or never read here
                List<String> reasons = b.validate(id.jobName);
                if (!reasons.isEmpty()) {
                    ConfigRejections.count("REJECTED");
                    activate(state, b, deploymentId, true);         // F4: the refused version holds its slot
                    out.add(ConfigAck.nack(id, deploymentId, bundleId, phase, b.hash, String.join("; ", reasons)));
                    return out;
                }
                state.put(KEY_PREPARED + b.hash, root.get("bundle").toString());
            }
            activate(state, b, deploymentId, false);
            out.add(ConfigAck.ack(id, deploymentId, bundleId, phase, b.hash));
            return out;
        }
        ConfigRejections.count("UNKNOWN_PHASE");
        out.add(ConfigAck.nack(id, deploymentId, bundleId, phase, b.hash, "UNKNOWN_PHASE: " + phase));
        return out;
    }

    /**
     * F2 fix (F2, F4): puts the deployment into its scope's active list. Its identity is the deployment id (the hash when
     * the id is empty). The same deployment with the same hash and effective time already there, equally refused or not,
     * changes nothing: no epoch, no move. Otherwise it replaces its own deployment's entry (never another deployment's
     * with the same hash), the list is kept in effective-time order and the smallest effective times leave above
     * ACTIVE_HISTORY: the list is the newest-effective deployments whatever the read order. A STATE_BOUNDARY bundle opens
     * an epoch when it enters as applied; a refused one never does.
     */
    static void activate(BroadcastState<String, String> state, GateConfigBundle b, String deploymentId, boolean rejected) throws Exception {
        String key = KEY_ACTIVE + b.scopeKey();
        String identity = identity(deploymentId, b.hash);
        List<JsonNode> next = new ArrayList<>();
        if (state.contains(key)) {
            for (JsonNode e : MAPPER.readTree(state.get(key))) {
                if (!identity.equals(entryIdentity(e))) next.add(e);
                else if (b.hash.equals(e.path("hash").asText("")) && b.effectiveFromMs == e.path("effective_from_ms").asLong(0L)
                        && rejected == e.path("rejected").asBoolean(false)) return;      // re-delivered: nothing changes
            }
        }
        int epoch = currentEpoch(state);
        if (!rejected && "STATE_BOUNDARY".equals(b.changeClass)) {
            epoch += 1;
            state.put(KEY_EPOCH, Integer.toString(epoch));
        }
        ObjectNode entry = MAPPER.createObjectNode();
        entry.put("hash", b.hash);
        entry.put("bundle_id", b.bundleId);
        entry.put("effective_from_ms", b.effectiveFromMs);
        entry.put("epoch", epoch);
        entry.put("change_class", b.changeClass);
        entry.put("deployment_id", deploymentId);
        if (rejected) entry.put("rejected", true);
        next.add(entry);
        next.sort(BY_EFFECTIVE_TIME);
        while (next.size() > ACTIVE_HISTORY) next.remove(0);
        ArrayNode list = MAPPER.createArrayNode();
        list.addAll(next);
        state.put(key, list.toString());
    }

    private static String identity(String deploymentId, String hash) {
        return deploymentId == null || deploymentId.isEmpty() ? "hash:" + hash : "deployment:" + deploymentId;
    }

    private static String entryIdentity(JsonNode entry) {
        return identity(entry.path("deployment_id").asText(""), entry.path("hash").asText(""));
    }

    /**
     * F2 fix (F5): a restored broadcast state checked again under the running catalogue. Each stored bundle approved under
     * another catalogue is validated by its content ({@link GateConfigBundle#validate}); one that fails loses its content,
     * every applied entry with its hash is marked refused, and one APPLY NACK per such entry is returned for the operator
     * to emit from its first element. Under the same catalogue nothing is written. Deterministic, so every subtask's copy
     * of the broadcast state ends the same.
     */
    public static List<RestoredNack> recheckRestored(BroadcastState<String, String> state, String jobName) throws Exception {
        String running = PropertyCatalogue.current().catalogueHash();
        List<String> preparedKeys = new ArrayList<>();
        List<String> activeKeys = new ArrayList<>();
        for (Map.Entry<String, String> e : state.entries()) {
            if (e.getKey().startsWith(KEY_PREPARED)) preparedKeys.add(e.getKey());
            else if (e.getKey().startsWith(KEY_ACTIVE)) activeKeys.add(e.getKey());
        }
        Collections.sort(preparedKeys);
        Collections.sort(activeKeys);
        List<RestoredNack> nacks = new ArrayList<>();
        for (String key : preparedKeys) {
            GateConfigBundle b = GateConfigBundle.parse(state.get(key));
            if (running.equals(b.catalogueHash)) continue;
            List<String> reasons = b.validate(jobName);
            if (reasons.isEmpty()) continue;
            ConfigRejections.count("REJECTED");
            state.remove(key);
            String hash = key.substring(KEY_PREPARED.length());
            for (String activeKey : activeKeys) {
                ArrayNode list = (ArrayNode) MAPPER.readTree(state.get(activeKey));
                boolean changed = false;
                for (JsonNode e : list) {
                    if (!hash.equals(e.path("hash").asText("")) || e.path("rejected").asBoolean(false)) continue;
                    ((ObjectNode) e).put("rejected", true);
                    nacks.add(new RestoredNack(e.path("deployment_id").asText(""), e.path("bundle_id").asText(""), hash, String.join("; ", reasons)));
                    changed = true;
                }
                if (changed) state.put(activeKey, list.toString());
            }
        }
        return nacks;
    }

    /** One APPLY NACK found by {@link #recheckRestored}; the operator emits it with its own identity. */
    public static final class RestoredNack {
        final String deploymentId;
        final String bundleId;
        final String hash;
        final String reason;

        RestoredNack(String deploymentId, String bundleId, String hash, String reason) {
            this.deploymentId = deploymentId;
            this.bundleId = bundleId;
            this.hash = hash;
            this.reason = reason;
        }

        public String record(ConfigAck.WorkerIdentity id) {
            return ConfigAck.nack(id, deploymentId, bundleId, "APPLY", hash, reason);
        }
    }

    /** null when the signature verifies; else the NACK reason. A worker without a key cannot attribute any bundle. */
    static String verify(JsonNode message, String hmacKey) {
        if (hmacKey == null || hmacKey.isEmpty()) return "UNSIGNED: this worker has no gate-config key configured (CPLM_GATE_CONFIG_KEY)";
        String sig = message.path("signature").asText("");
        if (sig.isEmpty()) return "UNSIGNED: the message carries no signature";
        String expected = CanonicalJson.signature(message.get("bundle"), hmacKey);
        return expected.equalsIgnoreCase(sig) ? null : "UNSIGNED: the signature does not verify with this worker's key";
    }

    public static int currentEpoch(BroadcastState<String, String> state) throws Exception {
        String e = state.get(KEY_EPOCH);
        return e == null ? 0 : Integer.parseInt(e);
    }
}
