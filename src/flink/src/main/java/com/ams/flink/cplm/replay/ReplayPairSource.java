package com.ams.flink.cplm.replay;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.ondemand.EvaluationSources;
import com.ams.flink.cplm.structure.PairContext;
import com.ams.flink.cplm.structure.StructureTimeline;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.io.Serializable;
import java.nio.charset.StandardCharsets;
import java.util.Base64;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * CHG-347 (loop types Phase 4, item 4.4): the cascade context of the historical replay / rebuild job
 * (CplmHistoricalReplayJob, historian source) - {@code --structures-b64} and {@code --context-loops-b64} as cplm-api sends
 * them to the backfill recalculation, and the partner's historian samples of each window. A loop the arguments do not
 * list and that has no partner gets no context: its windows are evaluated exactly as before Phase 4.
 */
public final class ReplayPairSource implements Serializable {
    private static final long serialVersionUID = 1L;
    private static final ObjectMapper MAPPER = new ObjectMapper();
    /** A window is at most 24 h: a 1 s grid's day plus margin. */
    private static final long MAX_ROWS = 110_000L;

    private final StructureTimeline timeline;
    /** partner -> {device, loop type, site, asset id, grid seconds}. */
    private final HashMap<String, String[]> contextLoops;
    private final String loopDevice;
    private final EvaluationSources.Historian historian;

    public ReplayPairSource(StructureTimeline timeline, Map<String, String[]> contextLoops, String loopDevice, EvaluationSources.Historian historian) {
        this.timeline = timeline == null ? StructureTimeline.EMPTY : timeline;
        this.contextLoops = new HashMap<>(contextLoops == null ? new HashMap<>() : contextLoops);
        this.loopDevice = loopDevice;
        this.historian = historian;
    }

    /** From the job's arguments; null when no --structures-b64 came (the replay as before). */
    public static ReplayPairSource fromArgs(String structuresB64, String contextLoopsB64, String loopDevice, EvaluationSources.Historian historian) {
        StructureTimeline t = StructureTimeline.fromB64(structuresB64);
        if (t.isEmpty()) return null;
        Map<String, String[]> ctx = new HashMap<>();
        if (contextLoopsB64 != null && !contextLoopsB64.trim().isEmpty()) {
            try {
                JsonNode list = MAPPER.readTree(new String(Base64.getDecoder().decode(contextLoopsB64.trim()), StandardCharsets.UTF_8));
                for (JsonNode n : list) {
                    String id = n.path("loop_id").asText(null);
                    if (id == null) continue;
                    ctx.put(id, new String[]{text(n, "iotdb_device"), text(n, "loop_type"), text(n, "site"), text(n, "asset_uuid"),
                            String.valueOf(n.path("grid_seconds").asInt(0))});
                }
            } catch (java.io.IOException | IllegalArgumentException e) {
                throw new IllegalArgumentException("--context-loops-b64 does not decode to a JSON list: " + e.getMessage(), e);
            }
        }
        return new ReplayPairSource(t, ctx, loopDevice, historian);
    }

    private static String text(JsonNode n, String f) {
        JsonNode v = n.get(f);
        return v == null || v.isNull() || v.asText().trim().isEmpty() ? null : v.asText().trim();
    }

    /** The window's context; null for a loop with no structure period and no partner in [startMs, endMs). */
    public PairContext context(String loopId, long startMs, long endMs, CplmDynamicsParameterSetSupport.Lookup lookup) throws Exception {
        Set<String> partners = timeline.partners(loopId, startMs, endMs, lookup);
        if (partners.isEmpty() && !timeline.lists(loopId)) return null;
        Map<String, List<CplmNormalizedSample>> samples = new LinkedHashMap<>();
        for (String p : partners) {
            String[] c = contextLoops.get(p);
            String device = c != null && c[0] != null ? c[0] : sibling(p);
            List<CplmNormalizedSample> read = historian.read(device, p, c == null ? null : c[1], startMs, endMs, MAX_ROWS);
            if (c != null) {
                int grid = Integer.parseInt(c[4]);
                for (CplmNormalizedSample s : read) {
                    if (s.site == null || s.site.isEmpty()) s.site = c[2];
                    if (s.assetUuid == null || s.assetUuid.isEmpty()) s.assetUuid = c[3];
                    if (s.gridSeconds <= 0 && grid > 0) s.gridSeconds = grid;
                }
            }
            samples.put(p, read);
        }
        return new PairContext(timeline, lookup, samples);
    }

    /** A partner without a context entry lives under the replayed loop's own historian root. */
    private String sibling(String partner) {
        int cut = loopDevice == null ? -1 : loopDevice.lastIndexOf('.');
        return cut < 0 ? IotDbBoundedSource.devicePathFor("root.site1.cpm", partner)
                : IotDbBoundedSource.devicePathFor(loopDevice.substring(0, cut), partner);
    }
}
