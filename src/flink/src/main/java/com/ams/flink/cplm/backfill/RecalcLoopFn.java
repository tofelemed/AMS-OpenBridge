package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.CplmParameterSetBroadcastSupport;
import com.ams.flink.cplm.CplmParameterUpdateReader;
import com.ams.flink.cplm.CplmPeerFanoutSupport;
import com.ams.flink.cplm.condition.ConditionEvent;
import com.ams.flink.cplm.config.ConfigRejections;
import com.ams.flink.cplm.ondemand.EvaluationSources;
import com.ams.flink.cplm.replay.BoundedBundle;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.streaming.api.functions.ProcessFunction;
import org.apache.flink.util.Collector;
import org.apache.flink.util.OutputTag;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.function.Consumer;

/**
 * CHG-232 (Task 3.2): recalculates one loop per element - reads the loop's samples and its configured peers' samples
 * from the historian for [read-from, last mark), resolves its profile the way the live jobs do, walks the marks
 * ({@link RecalcWalk}) and emits the target verdicts as BACKFILL gate results. One loop's samples (about 4-5 days)
 * are held at a time per subtask. CHG-232 (3.2b): the boundary evidence sets of its target marks ({@link RecalcEvidence})
 * leave through the {@link #EVIDENCE} side output, as the live jobs' evidence does. CHG-235: the System Response events
 * and condition events of the recalculated range leave through {@link #RESPONSES} and {@link #CONDITIONS}.
 */
public final class RecalcLoopFn extends ProcessFunction<String, String> {
    private static final long serialVersionUID = 1L;
    /** CHG-232 (3.2b): the evidence records (EvidenceKafkaRecords JSON) leave through this side output. */
    public static final OutputTag<String> EVIDENCE = new OutputTag<String>("cplm-backfill-evidence") {
    };
    /** CHG-235 (Task 4.2 Part A): the recalculated System Response events (G12 result JSON, purpose BACKFILL). */
    public static final OutputTag<String> RESPONSES = new OutputTag<String>("cplm-backfill-responses") {
    };
    /** CHG-235 (Task 4.3 Part A): the recalculated condition events (CLOSED condition JSON, purpose BACKFILL). */
    public static final OutputTag<String> CONDITIONS = new OutputTag<String>("cplm-backfill-conditions") {
    };
    private final RecalcPlan plan;
    private final List<String> parameterUpdates;
    private final EvaluationSources.Historian historian;
    /** CHG-306 (H2.5): the DEVICE_INTERVAL records of the health context topic, read once by the driver. */
    private List<String> healthRecords = new ArrayList<>();
    private transient java.util.Map<String, List<com.ams.flink.cplm.health.HealthInterval>> devices;
    private transient CplmDynamicsParameterSetSupport.MapLookup lookup;
    /** CHG-239 (3.6): the decoded series of the current component's loops, and the component's loop-to-component map. */
    private transient RecalcSeriesCache cache;
    private transient Map<String, String> componentOf;
    private transient String component;

    /** {@code parameterUpdates}: the registry's metadata records, read once by the driver (CplmParameterUpdateReader). */
    public RecalcLoopFn(RecalcPlan plan, List<String> parameterUpdates, EvaluationSources.Historian historian) {
        this.plan = plan;
        this.parameterUpdates = parameterUpdates == null ? new ArrayList<>() : new ArrayList<>(parameterUpdates);
        this.historian = historian;
    }

    /** CHG-306: the device intervals ({@link CplmParameterUpdateReader#readDeviceIntervals}); none = health as before H2. */
    public RecalcLoopFn withHealthRecords(List<String> records) {
        this.healthRecords = records == null ? new ArrayList<>() : new ArrayList<>(records);
        return this;
    }

    @Override
    public void open(Configuration parameters) {
        lookup = CplmParameterUpdateReader.lookupFrom(parameterUpdates);
        devices = com.ams.flink.cplm.health.HealthHistory.devices(healthRecords);
        cache = new RecalcSeriesCache(plan.seriesCache);
        componentOf = RecalcGrouping.components(plan, lookup);
        component = null;
    }

    /** CHG-239: a new component shares no series with the last one - its held series are dropped. */
    private void enterComponent(String loopId) {
        String c = componentOf.get(loopId);
        if (c != null && !c.equals(component)) cache.clear();
        component = c;
    }

    /** CHG-239 test seam: the series cache of this operator instance. */
    RecalcSeriesCache cache() {
        return cache;
    }

    @Override
    public void processElement(String loopId, Context ctx, Collector<String> out) throws Exception {
        recalculate(loopId, out::collect, record -> ctx.output(EVIDENCE, record), record -> ctx.output(RESPONSES, record),
                record -> ctx.output(CONDITIONS, record));
    }

    /** One loop's gate rows and evidence only (the recalculated events dropped): the Task 3.2 / 3.2b test seam. */
    public void recalculate(String loopId, Consumer<String> rows, Consumer<String> evidence) throws Exception {
        recalculate(loopId, rows, evidence, record -> { }, record -> { });
    }

    /**
     * One loop (the operator's element, and the test seam): its target verdicts to {@code rows} as gate-results JSON, the
     * boundary sets of its target boundary marks to {@code evidence} record by record. A set is built before its verdict
     * is stamped for the gate-results topic, as the live fusion job builds its evidence before the verdict leaves.
     * CHG-235: the condition events of the recalculated range to {@code conditions} as the walk's condition replay gives
     * them ({@link RecalcConditions}), then the System Response events of the range to {@code responses}
     * ({@link RecalcResponse}: the live Response job's step replayed over the walk's samples; CHG-239 (3.7) with the run's
     * gap only the events around it are sent and fitted - response_events_evaluated on the log line counts the fits).
     */
    public void recalculate(String loopId, Consumer<String> rows, Consumer<String> evidence, Consumer<String> responses,
                            Consumer<String> conditions) throws Exception {
        long started = System.currentTimeMillis();
        long t0 = System.nanoTime();
        long hits0 = cache.hits(), misses0 = cache.misses();
        enterComponent(loopId);
        RecalcWalk.Inputs in = inputs(plan, lookup, parameterUpdates.size(), historian, loopId, cache)
                .withHealth(com.ams.flink.cplm.health.HealthHistory.timeline(loopId, lookup, devices));
        long readNs = System.nanoTime() - t0;
        long[] evidenceNs = {0};
        int[] emitted = {0, 0, 0, 0, 0};                      // rows, evidence sets, evidence records, condition events, assumed rows
        long walkStart = System.nanoTime();
        List<CplmNormalizedSample> replayed = RecalcWalk.run(plan, in, new RecalcWalk.Listener() {
            @Override
            public void step(long mark, String kind, List<String> prior, CplmLongDiagnosticsResult longResult, CplmGateResult result,
                             boolean emit, boolean qualityAssumed) throws Exception {
                if (!emit) return;
                if (RecalcEvidence.due(plan, loopId, kind, mark)) {
                    long e0 = System.nanoTime();
                    emitted[2] += RecalcEvidence.emit(plan, longResult, result, mark, evidence);
                    evidenceNs[0] += System.nanoTime() - e0;
                    emitted[1]++;
                }
                // final review C-I3 (ruling (b)): a window over historian rows without a stored quality says so
                rows.accept(CplmBackfillRecalcJob.backfillJson(result, plan.analysisRunId, qualityAssumed));
                emitted[0]++;
                if (qualityAssumed) emitted[4]++;
            }

            @Override
            public void condition(ConditionEvent event, long firstSampleMs) {
                if (!RecalcConditions.emits(plan, event, firstSampleMs)) return;
                conditions.accept(RecalcConditions.json(event, plan.analysisRunId));
                emitted[3]++;
            }
        });
        long walkNs = System.nanoTime() - walkStart - evidenceNs[0];     // walk_ms: the walk without the evidence's own time
        long w0 = System.nanoTime();
        List<CplmNormalizedSample> warmup = responsePrefix(plan, historian, loopId, in.gridSeconds);
        readNs += System.nanoTime() - w0;                               // the response warm-up read is a read
        w0 = System.nanoTime();
        long r0;
        List<CplmNormalizedSample> partnerFeed = RecalcPartnerFeed.of(plan, historian, loopId, in, warmup, lookup);   // CHG-346
        readNs += System.nanoTime() - w0;
        r0 = System.nanoTime();
        RecalcResponse.Counts responded = RecalcResponse.replay(plan, loopId, warmup, replayed, partnerFeed, in.profile.get(), in.health,
                responses,
                (event, result, emit) -> { });
        long responseNs = System.nanoTime() - r0;                        // response_ms: the whole replay (capture and fits)
        System.out.println("CPLM_BACKFILL_RECALC_LOOP run=" + plan.analysisRunId + " loop=" + loopId + " samples=" + in.own.size()
                + " peers=" + in.peers.size() + " emitted=" + emitted[0] + " quality_assumed=" + emitted[4] + " evidence_sets=" + emitted[1]
                + " evidence_records=" + emitted[2] + " condition_events=" + emitted[3] + " response_warmup_samples=" + warmup.size()
                + " response_events=" + responded.sent + " response_events_evaluated=" + responded.evaluated
                + " ms=" + (System.currentTimeMillis() - started)
                + " read_ms=" + readNs / 1_000_000L + " walk_ms=" + walkNs / 1_000_000L + " evidence_ms=" + evidenceNs[0] / 1_000_000L
                + " response_ms=" + responseNs / 1_000_000L + " cache_hits=" + (cache.hits() - hits0)
                + " cache_misses=" + (cache.misses() - misses0));
    }

    /**
     * CHG-235 (ruling on concern 1): the loop's samples of [read-from - response warm-up, read-from), for the System Response
     * replay only - valid, time order, each timestamp once (the walk's memory rule); empty when the warm-up is 0. Read after
     * the walk, with its own row limit. CHG-239 (Task 3.7): read with the run's gap too - the capture runs over the same
     * stream as without it (variant b, see {@link RecalcResponse}), so every event of W comes out as the full replay's.
     */
    static List<CplmNormalizedSample> responsePrefix(RecalcPlan plan, EvaluationSources.Historian historian, String loopId,
                                                     int gridSeconds) throws Exception {
        if (plan.responseWarmupMs <= 0) return java.util.Collections.emptyList();
        long from = plan.responseReadFromMs();
        return RecalcWalk.memory(historian.read(plan.deviceOf(loopId), loopId, plan.loopTypeOf(loopId), from, plan.readFromMs,
                RecalcPlan.rowLimit(from, plan.readFromMs)), gridSeconds);
    }

    /** One loop's inputs, the registry read from {@code updates} (the test seam of {@link #recalculate}). */
    static RecalcWalk.Inputs inputs(RecalcPlan plan, List<String> updates, EvaluationSources.Historian historian, String loopId) throws Exception {
        return inputs(plan, CplmParameterUpdateReader.lookupFrom(updates), updates.size(), historian, loopId, new RecalcSeriesCache(0));
    }

    /**
     * The registry gives the configured peers (the live fan-out's parsing, {@link CplmPeerFanoutSupport#peersOf}) and the
     * evidence attribute the fusion job's profile join stamps. {@code revision}: the control records applied - what the
     * live fan-out's counter counts (it reads the gate-config topic too, so the numbers differ; G13 only reports it).
     */
    private static RecalcWalk.Inputs inputs(RecalcPlan plan, CplmDynamicsParameterSetSupport.MapLookup lookup, long revision,
                                            EvaluationSources.Historian historian, String loopId, RecalcSeriesCache cache) throws Exception {
        RecalcPlan.Loop loop = plan.loop(loopId);
        if (loop == null) throw new IllegalArgumentException("loop " + loopId + " is not in --loops-b64");
        List<CplmNormalizedSample> own = cache.get(loopId, () -> read(historian, plan, loopId));
        List<String> peers = CplmPeerFanoutSupport.peersOf(loopId, lookup);
        Map<String, List<CplmNormalizedSample>> peerSamples = new LinkedHashMap<>();
        for (String peer : peers) {
            peerSamples.put(peer, cache.get(peer, () -> read(historian, plan, peer)));
        }
        String evidence = lookup.get(loopId + ":" + CplmParameterSetBroadcastSupport.ATTR_LOOP_EVIDENCE);
        RecalcWalk.Inputs in = new RecalcWalk.Inputs(loopId, own, peerSamples, peers, revision, loop.site, loop.assetUuid, loop.gridSeconds,
                () -> profileFor(loop, lookup, plan.bundle), evidence)
                .withLoopStructures(id -> CplmLoopStructureParser.of(id, lookup));    // CHG-261: as the live profile join
        // CHG-344 (Phase 4, 4.3): a loop that is, or was, a cascade member in the range: the structure valid at each instant
        // and the partner's samples, as live had them; every other loop walks exactly as before
        java.util.Set<String> partners = plan.structures.partners(loopId, plan.readFromMs, plan.lastMarkMs, lookup);
        if (partners.isEmpty() && !plan.structures.lists(loopId)) return in;
        Map<String, List<CplmNormalizedSample>> partnerSamples = new LinkedHashMap<>();
        for (String partner : partners) partnerSamples.put(partner, stampPartner(plan, partner, cache.get(partner, () -> read(historian, plan, partner))));
        return in.withPartners((id, t) -> plan.structures.at(id, t, lookup), partnerSamples);
    }

    /**
     * CHG-344: what the live tuples of a partner carry and the historian does not store - its site, asset id and declared
     * grid (a run loop's or a {@code --context-loops-b64} entry's; the loop type comes with the read).
     */
    static List<CplmNormalizedSample> stampPartner(RecalcPlan plan, String partner, List<CplmNormalizedSample> samples) {
        RecalcPlan.Loop l = plan.loop(partner);
        if (l == null) l = plan.contextLoop(partner);
        if (l == null) return samples;
        for (CplmNormalizedSample s : samples) {
            if (s.site == null || s.site.trim().isEmpty()) s.site = l.site;
            if (s.assetUuid == null || s.assetUuid.trim().isEmpty()) s.assetUuid = l.assetUuid;
            if (s.gridSeconds <= 0 && l.gridSeconds > 0) s.gridSeconds = l.gridSeconds;
        }
        return samples;
    }

    /** A loop's (or peer's) historian samples in [read-from, last mark); more than {@link RecalcPlan#rowLimit()} rows fails the run. */
    static List<CplmNormalizedSample> read(EvaluationSources.Historian historian, RecalcPlan plan, String loopId) throws Exception {
        return historian.read(plan.deviceOf(loopId), loopId, plan.loopTypeOf(loopId), plan.readFromMs, plan.lastMarkMs, plan.rowLimit());
    }

    /**
     * The profile as the live profile join resolves it (CplmParameterSetBroadcastSupport's ProfileBroadcastFn.resolve):
     * pack + registry attributes, a rejected attribute falling back to the class pack; then the segment's deployed bundle
     * where the live join selects the effective one (cplm-api cuts segments where the governing bundle changes).
     */
    static CplmLoopDynamicsProfile profileFor(RecalcPlan.Loop loop, CplmDynamicsParameterSetSupport.Lookup lookup, BoundedBundle bundle) {
        CplmLoopDynamicsProfile profile;
        try {
            profile = CplmDynamicsParameterSetSupport.resolve(loop.loopId, loop.loopType, loop.assetUuid, lookup);
        } catch (IllegalArgumentException e) {
            ConfigRejections.count("PROFILE_ATTRIBUTE_REJECTED");
            System.out.println("CPLM_PROFILE_ATTRIBUTE_REJECTED loop=" + loop.loopId + " bounded=true reason=" + e.getMessage());
            profile = CplmDynamicsParameterSetSupport.resolveDefault(loop.loopId, loop.loopType, loop.assetUuid);
        }
        return bundle == null ? profile : bundle.apply(profile);
    }
}
