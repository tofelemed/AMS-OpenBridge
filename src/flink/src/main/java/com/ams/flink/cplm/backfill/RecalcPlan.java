package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.contract.CplmTopics;
import com.ams.flink.cplm.contract.LiveTopics;
import com.ams.flink.cplm.evidence.EvidencePolicy;
import com.ams.flink.cplm.replay.BoundedBundle;
import com.ams.flink.cplm.response.ResponseJobConfig;
import com.ams.flink.cplm.replay.IotDbBoundedSource;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.io.Serializable;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Base64;
import java.util.Collections;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * CHG-232 (Task 3.2): what one recalculation run evaluates - the program arguments cplm-api's BackfillArgs builds
 * (Task 3.4, data-gap backfill plan), parsed exactly:
 * <ul>
 *   <li>{@code --analysis-run-id}, {@code --brokers};</li>
 *   <li>{@code --loops-b64}: base64 JSON {@code [{loop_id, site, loop_type, iotdb_device}]};</li>
 *   <li>{@code --read-from-ms} (warm-up included), {@code --first-mark-ms}, {@code --last-mark-ms};</li>
 *   <li>{@code --targets-b64}: base64 JSON {@code [{loop_id, window_kind, from_ms, to_ms}]}, every 15-minute mark from
 *       from_ms to to_ms inclusive; absent = every mark;</li>
 *   <li>{@code --bundle-hash}, {@code --bundle-properties-b64}: the deployed bundle's own layer values
 *       ({@link BoundedBundle}); absent = no bundle governs (the class pack and the registry do);</li>
 *   <li>{@code --parallelism} (default 2).</li>
 * </ul>
 * Each loop may carry {@code asset_uuid} (cplm-api sends cpm.loop_registry.asset_id, null when none): the asset id
 * the live tuples carry - stamped on the samples and used for the profile override lookup, as live.
 * {@code --fuse-window-kinds} (final review C-I2, ruling (c)): the window kinds the live Fusion job fuses - cplm-api passes
 * its Cplm:Backfill:WindowKinds, so the two cannot diverge; default 12h,24h (the Fusion job's own default). The run fuses
 * and emits these kinds only, and "no --targets-b64" means every mark of these kinds; a kind the Long job does not
 * compute (4h, 12h, 24h) fails the run.
 * Optional and not sent by cplm-api today: {@code --iotdb-host / -port / -user / -password} (else the TaskManager's
 * environment, as the on-demand job reads it), and per loop {@code grid_seconds} (the grid the live tuples declare; 0 =
 * estimated from the samples).
 * CHG-232 (3.2b), optional: the live Long and Fusion jobs' evidence arguments, parsed by their own
 * {@link EvidencePolicy#fromArgs} - {@code --plant-time-zone}, {@code --plant-day-start}, {@code --evidence-boundary-kinds},
 * {@code --evidence-emit}, {@code --evidence-max-cycles}. Without {@code --plant-time-zone} the run emits no evidence: a
 * UTC default would stamp boundaries the live jobs never had.
 * CHG-235, optional: {@code --response-backfill-topic} (default traverse.cpa.clpm.response.results.backfill.v1) and
 * {@code --condition-backfill-topic} (default traverse.cpa.clpm.condition.backfill.v1), where the recalculated events go -
 * any topic the live stack uses, or another backfill path's, is refused (ruling 28 Nov; final review C,
 * {@link LiveTopics}); {@code --evidence-topic} (default the live one; any other live topic is refused); the live Response job's
 * own settings ({@code --g12-*}, {@code --response-capture-modes}; absent = its defaults, which the plant runs); and
 * {@code --response-warmup-ms} (default that job's longest capture), read before read-from by the response replay only.
 * CHG-239 (Task 3.7, option A), optional: {@code --gap-from-ms} / {@code --gap-to-ms}, the backfill run's loaded range
 * (cplm-api 6.2i), both or neither - see {@link #gapGiven}.
 */
public final class RecalcPlan implements Serializable {
    private static final long serialVersionUID = 1L;
    private static final ObjectMapper MAPPER = new ObjectMapper();
    public static final long MARK_MS = 15L * 60_000L;
    public static final long DAY_MS = 24L * 3_600_000L;
    /** Final review C-I2: the kinds the Long job computes (LongMarkCalculator) - the only kinds a run can fuse. */
    static final Set<String> COMPUTED_KINDS = Collections.unmodifiableSet(new LinkedHashSet<>(java.util.Arrays.asList("4h", "12h", "24h")));
    /** CHG-232 (3.2b): the live jobs' evidence arguments, given to {@link EvidencePolicy#fromArgs} as the live jobs get them. */
    static final String[] EVIDENCE_ARGS = {"plant-time-zone", "plant-day-start", "evidence-boundary-kinds", "evidence-emit", "evidence-max-cycles"};
    /** The row budget of one read: a 1 s grid's day per day read (86,400 rows), plus 20 % (fix round 1: faster loops never fail). */
    static final long ROWS_PER_DAY = 86_400L;

    /** One loop of {@code --loops-b64}. */
    public static final class Loop implements Serializable {
        private static final long serialVersionUID = 1L;
        public final String loopId;
        public final String site;
        public final String loopType;
        public final String device;
        public final int gridSeconds;
        public final String assetUuid;

        Loop(String loopId, String site, String loopType, String device, int gridSeconds, String assetUuid) {
            this.loopId = loopId;
            this.site = site;
            this.loopType = loopType;
            this.device = device;
            this.gridSeconds = gridSeconds;
            this.assetUuid = assetUuid;
        }
    }

    public final String analysisRunId;
    public final String brokers;
    public final List<Loop> loops;
    public final long readFromMs;
    public final long firstMarkMs;
    public final long lastMarkMs;
    public final BoundedBundle bundle;
    public final int parallelism;
    public final Set<String> fuseKinds;
    public final String iotdbHost;
    public final int iotdbPort;
    /** Null = read on the TaskManager (IOTDB_USER / IOTDB_PASS), never shipped in the job graph. */
    public final String iotdbUser;
    public final String iotdbPassword;
    /** CHG-232 (3.2b): the live Long / Fusion jobs' evidence policy - its plant clock decides the boundary marks. */
    public final EvidencePolicy evidencePolicy;
    /** Why the run emits no evidence; null = it emits the boundary sets of its target marks. */
    public final String evidenceOffReason;
    /** CHG-235: the live Response job's settings, from the same arguments (--g12-*, --response-capture-modes). */
    public final ResponseJobConfig responseConfig;
    /** CHG-235 (ruling 28 Nov): where the recalculated System Response / condition events go - never the live topics. */
    public final String responseBackfillTopic;
    public final String conditionBackfillTopic;
    /** CHG-235 (Task 3.2b review, Minor 3): the evidence topic, a job argument as on the live jobs. */
    public final String evidenceTopic;
    /**
     * CHG-235 (ruling on Task 4.2A concern 1): how much the System Response replay alone reads before read-from
     * (--response-warmup-ms; default the live Response job's longest capture, maxCaptureS = 4 h), so a capture already
     * open at the range start is followed from its real step to its real close. The condition and gate replays keep
     * read-from. Limit: the default follows the job-level --g12-max-capture-s only. A capture longer than the warm-up
     * (a bundle allowing G12.capture_max_s above 4 h) that is open at read-from is not followed from its step, so a
     * step inside it can come back as a fresh event live never had - raise --response-warmup-ms to the longest capture
     * any bundle allows (prod_decision).
     */
    public final long responseWarmupMs;
    /**
     * CHG-239 (Task 3.6): {@code --series-cache}, how many decoded historian series one subtask keeps (LRU) so a loop that is
     * also another loop's peer is read once; 0 = off, every read goes to the historian and the loops are rebalanced
     * (the behaviour before 3.6). Default 4. See {@link RecalcSeriesCache}, {@link RecalcGrouping}.
     */
    public final int seriesCache;
    /**
     * CHG-239 (Task 3.7, option A): whether the run's loaded range came ({@code --gap-from-ms} / {@code --gap-to-ms}: the
     * backfill run event's from_ms / to_ms, the same for every part of the run). With it the System Response replay sends,
     * and fits, only the events whose step lies in W = [gap from - response warm-up, gap to + response warm-up] ∩
     * [first mark - 24 h, last mark] ({@link #responseEventsFromMs}, {@link #responseEventsToMs}), plus the first event after
     * W that leaves a holdout (RecalcResponse.Selection) - the live job stored every other one. Without it (an older
     * cplm-api) the replay sends and fits as before.
     */
    public final boolean gapGiven;
    /** CHG-239 (3.7): the run's loaded range in ms; 0 / 0 without {@link #gapGiven}. */
    public final long gapFromMs, gapToMs;
    /**
     * CHG-344 (loop types Phase 4, item 4.3), optional: {@code --structures-b64}, the structure each member loop (and its
     * partners) had in each period ({@link com.ams.flink.cplm.structure.StructureTimeline}); absent = every loop's registry
     * envelope as before. {@code --context-loops-b64}: the partners outside the run, in the {@code --loops-b64} shape -
     * read and stamped like a run loop, never a target. Absent = none (a partner outside the run is read on the run's root).
     */
    public final com.ams.flink.cplm.structure.StructureTimeline structures;
    public final List<Loop> contextLoops;
    /** loop|kind -> [from, to] mark ranges; null = every mark. */
    private final Map<String, List<long[]>> targets;
    private final String rootPrefixFallback;

    private RecalcPlan(ParameterTool p, Map<String, String> env) {
        analysisRunId = p.getRequired("analysis-run-id");
        brokers = p.get("brokers", env.getOrDefault("KAFKA_BROKERS", "kafka:9092"));
        rootPrefixFallback = env.getOrDefault("LOOP_ROOT_PREFIX", "root.site1.cpm");
        loops = parseLoops(decode(p.getRequired("loops-b64"), "--loops-b64"));
        structures = com.ams.flink.cplm.structure.StructureTimeline.fromB64(p.get("structures-b64", null));     // CHG-344
        contextLoops = p.has("context-loops-b64") ? parseLoops(decode(p.get("context-loops-b64"), "--context-loops-b64"))
                : Collections.<Loop>emptyList();
        readFromMs = Long.parseLong(p.getRequired("read-from-ms"));
        firstMarkMs = Long.parseLong(p.getRequired("first-mark-ms"));
        lastMarkMs = Long.parseLong(p.getRequired("last-mark-ms"));
        targets = p.has("targets-b64") ? parseTargets(decode(p.get("targets-b64"), "--targets-b64")) : null;
        bundle = BoundedBundle.fromArgs(p.get("bundle-hash", null), p.get("bundle-properties-b64", null));
        parallelism = Math.max(1, p.getInt("parallelism", 2));
        seriesCache = Math.max(0, p.getInt("series-cache", 4));
        fuseKinds = fuseKinds(p.get("fuse-window-kinds", "12h,24h"));
        iotdbHost = p.get("iotdb-host", env.getOrDefault("IOTDB_HOST", "ams-iotdb"));
        iotdbPort = p.getInt("iotdb-port", 6667);
        iotdbUser = p.get("iotdb-user", null);
        iotdbPassword = p.get("iotdb-password", null);
        if (p.has("plant-time-zone")) {
            evidencePolicy = evidencePolicy(p);       // an unknown zone or a bad day start fails the run, as a live submit
            evidenceOffReason = evidencePolicy.mode == EvidencePolicy.Mode.NONE ? "--evidence-emit none"
                    : evidencePolicy.boundaryKinds.isEmpty() ? "no --evidence-boundary-kinds" : null;
        } else {
            evidencePolicy = new EvidencePolicy(EvidencePolicy.Mode.NONE);
            evidenceOffReason = "no --plant-time-zone: the live jobs' plant clock is unknown (cplm-api passes it with the"
                    + " live jobs' --plant-time-zone / --plant-day-start / --evidence-boundary-kinds)";
        }
        responseBackfillTopic = p.get("response-backfill-topic", CplmTopics.RESPONSE_RESULTS_BACKFILL);
        conditionBackfillTopic = p.get("condition-backfill-topic", CplmTopics.CONDITION_BACKFILL);
        evidenceTopic = p.get("evidence-topic", CplmTopics.GATE_EVIDENCE);
        responseConfig = ResponseJobConfig.fromArgs(responseArgs(p));
        responseWarmupMs = responseWarmup(p, Math.round(responseConfig.maxCaptureS * 1000));
        long[] gap = gap(p);
        gapGiven = gap != null;
        gapFromMs = gapGiven ? gap[0] : 0;
        gapToMs = gapGiven ? gap[1] : 0;
        // ruling 28 Nov + final review C: each output on its own topic - never one the live stack uses, nor another
        // backfill path's; the evidence goes to the live evidence topic (no live Flink job reads it) or a non-live one
        LiveTopics.refuse("--response-backfill-topic", responseBackfillTopic, Collections.singleton(CplmTopics.RESPONSE_RESULTS_BACKFILL));
        LiveTopics.refuse("--condition-backfill-topic", conditionBackfillTopic, Collections.singleton(CplmTopics.CONDITION_BACKFILL));
        LiveTopics.refuse("--evidence-topic", evidenceTopic, Collections.singleton(CplmTopics.GATE_EVIDENCE));
        if (loops.isEmpty()) throw new IllegalArgumentException("--loops-b64 lists no loop");
        if (lastMarkMs < firstMarkMs) throw new IllegalArgumentException("--last-mark-ms " + lastMarkMs + " is before --first-mark-ms " + firstMarkMs);
        if (firstMarkMs < readFromMs + DAY_MS) {
            throw new IllegalArgumentException("--first-mark-ms " + firstMarkMs + " must be at least --read-from-ms + 24 h ("
                    + (readFromMs + DAY_MS) + "): a mark's 24 h window must lie inside the read");
        }
    }

    /** {@code env}: the submitting process's environment (brokers, IoTDB host and root prefix fallbacks). */
    public static RecalcPlan fromArgs(ParameterTool p, Map<String, String> env) {
        return new RecalcPlan(p, env == null ? Collections.emptyMap() : env);
    }

    /** The given evidence arguments, as {@code --name value} pairs, through the live jobs' parser. */
    private static EvidencePolicy evidencePolicy(ParameterTool p) {
        List<String> args = new ArrayList<>();
        for (String name : EVIDENCE_ARGS) {
            if (!p.has(name)) continue;
            args.add("--" + name);
            args.add(p.get(name));
        }
        return EvidencePolicy.fromArgs(args.toArray(new String[0]));
    }

    /** CHG-235: the live Response job's own arguments (--g12-*, --response-capture-modes), as --name value pairs for its parser. */
    private static String[] responseArgs(ParameterTool p) {
        List<String> args = new ArrayList<>();
        for (Map.Entry<String, String> e : p.toMap().entrySet()) {
            boolean response = "response-capture-modes".equals(e.getKey()) || "response-closed-loop-input-tests".equals(e.getKey());   // CHG-443
            if (!e.getKey().startsWith("g12-") && !response) continue;
            args.add("--" + e.getKey());
            args.add(e.getValue());
        }
        return args.toArray(new String[0]);
    }

    /** CHG-235: --response-warmup-ms, whole milliseconds, not negative; absent = {@code liveMaxCaptureMs}. */
    private static long responseWarmup(ParameterTool p, long liveMaxCaptureMs) {
        if (!p.has("response-warmup-ms")) return liveMaxCaptureMs;
        String v = p.get("response-warmup-ms");
        long ms;
        try {
            ms = Long.parseLong(v.trim());
        } catch (NumberFormatException e) {
            throw new IllegalArgumentException("--response-warmup-ms '" + v + "' is not a whole number of milliseconds", e);
        }
        if (ms < 0) throw new IllegalArgumentException("--response-warmup-ms " + ms + " must not be negative");
        return ms;
    }

    /**
     * CHG-239 (3.7): --gap-from-ms / --gap-to-ms, whole milliseconds, not negative, to not before from; null when neither
     * came. One alone fails the run: half a range would silently narrow (or widen) what is recalculated.
     */
    private static long[] gap(ParameterTool p) {
        boolean from = p.has("gap-from-ms"), to = p.has("gap-to-ms");
        if (!from && !to) return null;
        if (from != to) {
            throw new IllegalArgumentException("--" + (from ? "gap-to-ms" : "gap-from-ms") + " is missing: --gap-from-ms and"
                    + " --gap-to-ms come together (the backfill run's loaded range) or not at all");
        }
        long f = wholeMs(p, "gap-from-ms"), t = wholeMs(p, "gap-to-ms");
        if (t < f) throw new IllegalArgumentException("--gap-to-ms " + t + " is before --gap-from-ms " + f);
        return new long[]{f, t};
    }

    private static long wholeMs(ParameterTool p, String name) {
        String v = p.get(name);
        long ms;
        try {
            ms = Long.parseLong(v == null ? "" : v.trim());
        } catch (NumberFormatException e) {
            throw new IllegalArgumentException("--" + name + " '" + v + "' is not a whole number of milliseconds", e);
        }
        if (ms < 0) throw new IllegalArgumentException("--" + name + " " + ms + " must not be negative");
        return ms;
    }

    /**
     * Final review C-I2: --fuse-window-kinds, comma-separated, as the live Fusion job reads it (blanks dropped). A kind the
     * Long job never computes would silently recalculate nothing, so it fails the run; an empty list too.
     */
    static Set<String> fuseKinds(String raw) {
        Set<String> kinds = new LinkedHashSet<>();
        for (String k : raw.split(",")) if (!k.trim().isEmpty()) kinds.add(k.trim());
        if (kinds.isEmpty()) throw new IllegalArgumentException("--fuse-window-kinds '" + raw + "' names no window kind");
        for (String k : kinds) {
            if (!COMPUTED_KINDS.contains(k)) {
                throw new IllegalArgumentException("--fuse-window-kinds '" + raw + "': " + k + " is not a window kind the Long job"
                        + " computes " + COMPUTED_KINDS);
            }
        }
        return Collections.unmodifiableSet(kinds);
    }

    private static JsonNode decode(String b64, String arg) {
        try {
            JsonNode n = MAPPER.readTree(new String(Base64.getDecoder().decode(b64.trim()), StandardCharsets.UTF_8));
            if (!n.isArray()) throw new IllegalArgumentException(arg + " is not a JSON list");
            return n;
        } catch (java.io.IOException | IllegalArgumentException e) {
            throw new IllegalArgumentException(arg + " does not decode to a JSON list: " + e.getMessage(), e);
        }
    }

    private List<Loop> parseLoops(JsonNode list) {
        Map<String, Loop> out = new LinkedHashMap<>();
        for (JsonNode n : list) {
            String id = text(n, "loop_id");
            if (id == null) throw new IllegalArgumentException("--loops-b64 has an entry without loop_id: " + n);
            String device = text(n, "iotdb_device");
            out.put(id, new Loop(id, text(n, "site") == null ? "" : text(n, "site"), text(n, "loop_type"),
                    device != null ? device : IotDbBoundedSource.devicePathFor(rootPrefixFallback, id),
                    n.path("grid_seconds").asInt(0), text(n, "asset_uuid")));
        }
        return Collections.unmodifiableList(new ArrayList<>(out.values()));
    }

    private static Map<String, List<long[]>> parseTargets(JsonNode list) {
        Map<String, List<long[]>> out = new HashMap<>();
        for (JsonNode n : list) {
            String loop = text(n, "loop_id"), kind = text(n, "window_kind");
            if (loop == null || kind == null || !n.has("from_ms") || !n.has("to_ms")) {
                throw new IllegalArgumentException("--targets-b64 entry needs loop_id, window_kind, from_ms, to_ms: " + n);
            }
            out.computeIfAbsent(loop + "|" + kind, k -> new ArrayList<>()).add(new long[]{n.get("from_ms").asLong(), n.get("to_ms").asLong()});
        }
        return out;
    }

    private static String text(JsonNode n, String field) {
        JsonNode v = n.get(field);
        if (v == null || v.isNull()) return null;
        String s = v.asText().trim();
        return s.isEmpty() ? null : s;
    }

    public List<String> loopIds() {
        List<String> ids = new ArrayList<>();
        for (Loop l : loops) ids.add(l.loopId);
        return ids;
    }

    /** The loop of this run, or null (a peer outside the run). */
    public Loop loop(String loopId) {
        for (Loop l : loops) if (l.loopId.equals(loopId)) return l;
        return null;
    }

    public String loopTypeOf(String loopId) {
        Loop l = loop(loopId);
        if (l == null) l = contextLoop(loopId);                   // CHG-344: a partner outside the run
        return l == null ? null : l.loopType;
    }

    /** CHG-344: a partner outside the run ({@code --context-loops-b64}), or null. */
    public Loop contextLoop(String loopId) {
        for (Loop l : contextLoops) if (l.loopId.equals(loopId)) return l;
        return null;
    }

    /**
     * The historian device of a loop of the run, or of a peer outside it: the same root as the run's loops (cplm-api's
     * device is root + SafeNode(loop)), else LOOP_ROOT_PREFIX, else the writer's default root.site1.cpm.
     */
    public String deviceOf(String loopId) {
        Loop own = loop(loopId);
        if (own != null) return own.device;
        Loop context = contextLoop(loopId);                       // CHG-344: cplm-api names a partner's device
        if (context != null) return context.device;
        for (Loop l : loops) {
            String suffix = "." + IotDbBoundedSource.safeNode(l.loopId);
            if (l.device.endsWith(suffix)) return IotDbBoundedSource.devicePathFor(l.device.substring(0, l.device.length() - suffix.length()), loopId);
        }
        return IotDbBoundedSource.devicePathFor(rootPrefixFallback, loopId);
    }

    /**
     * CHG-235: the start of the recalculated range [first mark - 24 h, last mark] - the earliest 24 h window's start. The
     * recalculated events are those of this range; the read before it is the warm-up.
     */
    public long eventsFromMs() {
        return firstMarkMs - DAY_MS;
    }

    /** CHG-235 (ruling on concern 1): where the System Response replay starts reading - read-from less its warm-up. */
    public long responseReadFromMs() {
        return readFromMs - responseWarmupMs;
    }

    /** CHG-239 (3.7): W's start - the earliest step whose System Response event is sent; {@link #eventsFromMs} without a gap. */
    public long responseEventsFromMs() {
        return gapGiven ? Math.max(eventsFromMs(), gapFromMs - responseWarmupMs) : eventsFromMs();
    }

    /** CHG-239 (3.7): W's end - the latest step whose System Response event is sent; the last mark without a gap. */
    public long responseEventsToMs() {
        return gapGiven ? Math.min(lastMarkMs, gapToMs + responseWarmupMs) : lastMarkMs;
    }

    /** The first mark the walk computes: the first 15-minute mark with a full day of the read behind it. */
    public long walkStartMs() {
        return ceilMark(readFromMs + DAY_MS);
    }

    /**
     * Whether the verdict at {@code markMs} leaves the job: a fused kind, from the first mark to the last, and a target
     * when targets are given.
     */
    public boolean emits(String loopId, String windowKind, long markMs) {
        if (markMs < firstMarkMs || markMs > lastMarkMs || !fuseKinds.contains(windowKind)) return false;
        if (targets == null) return true;
        List<long[]> ranges = targets.get(loopId + "|" + windowKind);
        if (ranges == null) return false;
        for (long[] r : ranges) if (markMs >= r[0] && markMs <= r[1]) return true;
        return false;
    }

    /**
     * Target kinds no fusion job fuses (fix round 1: cplm-api plans 12h / 24h only; a 4h target that ever arrives is
     * ignored and the driver logs it - never a failure).
     */
    public Set<String> ignoredTargetKinds() {
        Set<String> out = new java.util.TreeSet<>();
        if (targets == null) return out;
        for (String key : targets.keySet()) {
            String kind = key.substring(key.lastIndexOf('|') + 1);
            if (!fuseKinds.contains(kind)) out.add(kind);
        }
        return out;
    }

    /** The row limit of one loop's read: read days x 86,400 x 1.2 (a 1 s grid's day, plus 20 %). */
    public long rowLimit() {
        return rowLimit(readFromMs, lastMarkMs);
    }

    /** ceil((to - from) / 1 day x 86,400 x 12 / 10), in whole numbers (a double 1.2 would round 4 days up a row). */
    static long rowLimit(long fromMs, long toMs) {
        long span = Math.max(0, toMs - fromMs);
        long denominator = DAY_MS * 10;
        return (span * ROWS_PER_DAY * 12 + denominator - 1) / denominator;
    }

    static long ceilMark(long ms) {
        long floor = ms - Math.floorMod(ms, MARK_MS);
        return floor == ms ? ms : floor + MARK_MS;
    }
}
