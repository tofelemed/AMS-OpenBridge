package com.ams.flink.cplm;

import org.apache.flink.api.common.state.ListState;
import org.apache.flink.api.common.state.ListStateDescriptor;
import org.apache.flink.api.common.state.MapState;
import org.apache.flink.api.common.state.MapStateDescriptor;
import org.apache.flink.api.common.state.ValueState;
import org.apache.flink.api.common.state.ValueStateDescriptor;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.metrics.Counter;
import org.apache.flink.streaming.api.datastream.BroadcastStream;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.datastream.SingleOutputStreamOperator;
import org.apache.flink.util.OutputTag;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import com.ams.flink.cplm.contract.CplmTopics;
import com.ams.flink.cplm.contract.LiveTopics;
import com.ams.flink.cplm.evidence.EvidenceEmission;
import com.ams.flink.cplm.evidence.EvidenceKafkaRecords;
import com.ams.flink.cplm.evidence.EvidencePolicy;
import com.ams.flink.cplm.evidence.EvidenceThrottle;
import org.apache.flink.streaming.api.environment.CheckpointConfig;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.streaming.api.functions.KeyedProcessFunction;
import org.apache.flink.util.Collector;

import java.util.ArrayList;
import java.util.Collections;
import java.util.Iterator;
import java.util.List;

/**
 * Stage 2 — Long-diagnostics job: rolling 4h/12h/24h windows via KeyedProcessFunction
 * (NOT built-in sliding windows — see build prompt §2.2).
 *
 * <p>Key by loop_id, maintain ListState rolling buffer evicted at event_ts - 24h - 10min cushion,
 * register event-time timers on 15-minute cadence, compute the 4h, 12h and 24h slices on each
 * timer. A slice with fewer than {@link LongMarkCalculator#MIN_SAMPLES} samples is not emitted at all, which is the
 * usual reason a sparse loop never produces a verdict. CHG-232: the slice calculation itself is
 * {@link LongMarkCalculator#compute}, shared with the bounded recalculation job.
 *
 * <p>CHG-226: every result carries {@code coverage_from_ms} / {@code warming_up} - whether its window opens
 * before the loop's buffer covers (a refill after a fresh submit), see {@link LongBufferCoverage}.
 *
 * <p>Only the 12h and 24h records trigger the fusion engine — see
 * {@code CplmGateFusionStreamJob.processElement2}. The API mirrors all of this in
 * {@code GET /api/v1/cpm/resolutions}; keep the two in step.
 *
 * <p>Source: cplm-normalized-source (existing topic, independent consumer group).
 * Sink: traverse.cpa.clpm.feature.long.v1 (matches existing topic name in CplmJobConfig defaults).
 *
 * <p>CHG-231 (live catch-up): a second source reads the backfill topic into the same memory only - a backfilled sample
 * never sets a timer and its input never holds the clock (always idle), see {@link #backfillInput}. It joins the live
 * samples in front of the profile join, so it is calculated under the loop's own profile ({@link #sampleInput}).
 */
public class CplmLongDiagnosticsStreamJob {

    // Re-emit diagnostics every 15 minutes (900_000 ms)
    private static final long TIMER_INTERVAL_MS = 15L * 60L * 1000L;
    // Retain 24h + 10min of data in rolling buffer
    private static final long BUFFER_RETENTION_MS = (24L * 60L + 10L) * 60L * 1000L;
    // CHG-232: the minimum slice size and the window lengths moved with the calculation to LongMarkCalculator
    /** CHG-231: the backfill source's operator prefix - uid cplm-long-backfill-source (CplmIngestPipeline.buildBackfill). */
    private static final String BACKFILL_SOURCE = "cplm-long";

    public static void main(String[] args) throws Exception {
        CplmJobConfig cfg = CplmJobConfig.fromArgs(args);
        cfg = cfg.forJob("AMS - CPLM Long Diagnostics Engine", "-long", null);

        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        configureCheckpointing(env);

        build(env, cfg, args);
        env.execute(cfg.jobName);
    }

    /**
     * v2.10.1 savepoint rehearsal (lab, 30 Nov): restored with a 10 h backlog, the job's first checkpoint waited behind
     * the mark timers past its 600 s timeout; with zero tolerated failures the job restarted from the savepoint and the
     * next checkpoint expired the same way - the loop CHG-038 fixed for the Short job. Long now takes the same settings
     * ({@link CplmCheckpointing}): an expired checkpoint is tolerated, the barrier overtakes a backlog, 15 min per
     * checkpoint; the 5 min cadence stays. RETAIN_ON_CANCELLATION stays for this job only: the savepoint procedure's
     * fallback (option A2) restores Long from a retained checkpoint.
     */
    static void configureCheckpointing(StreamExecutionEnvironment env) {
        CplmCheckpointing.configureBusyTolerant(env, 300_000, 120_000);
        env.getCheckpointConfig().setExternalizedCheckpointCleanup(
                CheckpointConfig.ExternalizedCheckpointCleanup.RETAIN_ON_CANCELLATION);
    }

    /** The job graph without execution (a test inspects its operator order). */
    public static void build(StreamExecutionEnvironment env, CplmJobConfig cfg, String[] args) {
        String evidenceTopic = argOr(args, "--evidence-topic", CplmTopics.GATE_EVIDENCE);
        // CHG-231 (final review C-I1): the sources are created in their v2.10.0 order - the live samples, the profile
        // join's control sources, the peer fan-out's control sources, then the backfill source. The control sources carry
        // no uid, their operator ids follow that order, and a savepoint of the previous job must find them where they were
        // (LongJobTopologyTest pins the v2.10.0 ids). The streams are joined in another order, see sampleInput.
        DataStream<CplmNormalizedSample> live = CplmIngestPipeline.parsed(env, cfg, "cplm-long-normalized-source");
        BroadcastStream<String> profiles = CplmParameterSetBroadcastSupport.sampleProfileControl(env, cfg);
        BroadcastStream<String> peerUpdates = CplmPeerFanoutSupport.peerUpdates(env, cfg);
        DataStream<CplmNormalizedSample> withPeers = sampleInput(live, backfillInput(env, cfg, evidenceTopic), profiles, peerUpdates, cfg);

        SingleOutputStreamOperator<CplmLongDiagnosticsResult> processed = withPeers
                .keyBy(CplmPeerFanoutSupport::windowKey)
                .process(new LongDiagnosticsProcessFunction(EvidencePolicy.fromArgs(args)))
                .name("cplm-long-diagnostics-keyed-process")
                .uid("cplm-long-diagnostics-keyed-process");
        DataStream<String> diagnostics = processed
                .map(CplmLongDiagnosticsResult::toJson)
                .name("cplm-long-diagnostics-serialize")
                .uid("cplm-long-diagnostics-serialize");

        // v2.5 (1G.3): evidence artifacts (manifest + chunks, keyed by method_run_id) ride a
        // side output to the evidence topic; the results topic stays exactly as it was.
        DataStream<String> evidence = processed.getSideOutput(LongDiagnosticsProcessFunction.EVIDENCE);
        CplmKafkaSink.attachKeyed(evidence, cfg, evidenceTopic, "cplm-long-evidence-sink", EvidenceKafkaRecords.KEY_FIELD);

        // Keyed by loop_id (audit-jobs.md A-F1): fusion's family-history persistence
        // is order-sensitive per loop; unkeyed records round-robined across the
        // 8 partitions could arrive out of emission order.
        CplmKafkaSink.attachKeyed(diagnostics, cfg, cfg.longFeatureTopic, "cplm-long-diagnostics-sink", "loop_id");
        // v2.5 (3A.2): announce what this job can be configured with (readable property ids, catalogue hash,
        // compiled capacity) on the gate-config ACK topic at every start - capability from the RUNNING job
        com.ams.flink.cplm.config.CapabilityRecord.announce(env, cfg, cfg.jobName, args);
    }

    /**
     * The keyed process's input. CHG-231 (live catch-up): the backfill topic's samples (historical = true) join the live
     * ones, so a gap's hours reach the loop's 24 h memory and its peers'. Final review C-I1: they join IN FRONT OF the
     * profile join, so a window made only of backfilled samples is calculated under the loop's registry and bundle
     * profile, exactly like a live one - not under the class default. Then the v2.5 (2F.1) peer fan-out: every sample
     * also reaches the loops that list its loop as a peer (tagged peerOfLoopId), so one keyed window holds a loop's own
     * samples AND its peers' for G13. {@code backfill} null = no backfill input.
     */
    static DataStream<CplmNormalizedSample> sampleInput(DataStream<CplmNormalizedSample> live, DataStream<CplmNormalizedSample> backfill,
                                                        BroadcastStream<String> profiles, BroadcastStream<String> peerUpdates,
                                                        CplmJobConfig cfg) {
        DataStream<CplmNormalizedSample> samples = backfill == null ? live : live.union(backfill);
        return CplmPeerFanoutSupport.connectPeerFanout(CplmParameterSetBroadcastSupport.connectSampleProfiles(samples, profiles, cfg), peerUpdates);
    }

    /**
     * CHG-231: the backfill samples source, or null when off ({@code --long-backfill-input false}). Its watermark strategy
     * is always idle, so it never holds the job's clock; that needs the periodic emit, hence the fail-fast. Final review
     * C (M4): {@code --backfill-topic} is never a topic the live stack uses - the job's own input would be read twice and
     * every live sample taken as historical - nor another backfill path's topic.
     */
    static DataStream<CplmNormalizedSample> backfillInput(StreamExecutionEnvironment env, CplmJobConfig cfg, String evidenceTopic) {
        if (!cfg.longBackfillInput) return null;
        LiveTopics.refuse("--backfill-topic", cfg.backfillTopic, Collections.singleton(CplmTopics.LOOP_SAMPLES_BACKFILL),
                cfg.inputTopic, cfg.outputTopic, cfg.shortFeatureTopic, cfg.longFeatureTopic, cfg.gateConfigTopic,
                cfg.gateConfigAcksTopic, CplmParameterSetBroadcastSupport.legacyMetadataTopic(),
                CplmParameterSetBroadcastSupport.parameterSetTopic(), evidenceTopic);
        long interval = env.getConfig().getAutoWatermarkInterval();
        if (interval <= 0) {
            throw new IllegalStateException("CHG-231: the Long job's backfill input needs a positive auto-watermark interval"
                    + " (pipeline.auto-watermark-interval is " + interval + " ms). Its always-idle watermark strategy marks the"
                    + " input idle on each periodic emit; without one the input holds the job's clock and no mark fires. Set a"
                    + " positive interval (Flink's default is 200 ms) or start the job with --long-backfill-input false.");
        }
        return CplmIngestPipeline.buildBackfill(env, cfg, BACKFILL_SOURCE);
    }

    private static String argOr(String[] args, String name, String def) {
        for (int i = 0; i + 1 < args.length; i++) if (name.equals(args[i])) return args[i + 1];
        return def;
    }

    /**
     * KeyedProcessFunction implementing the rolling-buffer long diagnostics.
     * <p>
     * Per build prompt §2.2: maintain ListState rolling buffer per loop_id,
     * evict at event_ts - 24h - 10min, register event-time timers every 15 minutes,
     * compute 4h + 12h + 24h slices from buffer on each timer firing.
     * <p>
     * State size estimate: ~0.83–1.38 MB per loop at 5s sampling over 24h (17,280 samples).
     */
    static class LongDiagnosticsProcessFunction
            extends KeyedProcessFunction<String, CplmNormalizedSample, CplmLongDiagnosticsResult> {

        /** v2.5 (1G.3): evidence records (EvidenceKafkaRecords JSON) leave through this side output. */
        static final OutputTag<String> EVIDENCE = new OutputTag<String>("cplm-long-evidence") {
        };
        private static final ObjectMapper MAPPER = new ObjectMapper();
        private final EvidencePolicy policy;

        private transient ListState<CplmNormalizedSample> rollingBuffer;
        /** v2.5 (2F.1): the peers' samples fanned out to this loop (peerOfLoopId == this key). */
        private transient ListState<CplmNormalizedSample> peerBuffer;
        private transient ValueState<Long> nextTimerTs;
        /** CHG-049: per loop (the key), by window kind - the last emitted finding signature and its time. */
        private transient MapState<String, String> lastEvidenceSig;
        private transient MapState<String, Long> lastEvidenceMs;
        /** CHG-226: per loop, from when the rolling buffer covers (LongBufferCoverage); a restore keeps it, absent = set from the buffer. */
        private transient ValueState<Long> coverageFromMs;
        /** CHG-231: backfilled samples dropped on arrival because they are already past the memory's horizon. */
        private transient Counter backfillSamplesTooOld;
        /** CHG-444: per loop, the highest eviction bound applied - the oldest time the memory surely still holds. */
        private transient ValueState<Long> memoryHorizonMs;
        /** CHG-444: marks calculated again for late samples (LongLateMarks). */
        private transient Counter lateMarkRecalcs;

        LongDiagnosticsProcessFunction() {
            this(new EvidencePolicy(EvidencePolicy.Mode.EPISODES));
        }

        LongDiagnosticsProcessFunction(EvidencePolicy policy) {
            this.policy = policy;
        }

        /** v2.5 (2C.1c): every gate's exact intermediates (LongArtifacts) when the policy says so; the
         *  intermediates are transient, so this runs before the result leaves the operator. */
        private void emitEvidence(OnTimerContext ctx, CplmLongDiagnosticsResult r, long nowMs) throws Exception {
            // CHG-049: nowMs is the timer timestamp, not wall-clock, so a replay throttles identically
            String sig = EvidenceThrottle.signature(r);
            // CHG-102 5a: a plant-boundary window (local 00:00 / 12:00) emits whatever the throttle or the policy says
            boolean boundary = policy.boundary(r.windowKind, nowMs);
            EvidenceThrottle.Action action = EvidenceThrottle.action(boundary, policy.emit(r),
                    lastEvidenceSig.get(r.windowKind), lastEvidenceMs.get(r.windowKind), sig, nowMs, policy.minIntervalMs);
            if (action == EvidenceThrottle.Action.CLEAR) {
                // CHG-102 5a: forget the finding, keep its time - a finding back inside the interval waits for it
                lastEvidenceSig.remove(r.windowKind);
                return;
            }
            if (action == EvidenceThrottle.Action.SKIP) return;
            // CHG-232 (3.2b): the artifacts, their stamp and their records are EvidenceEmission's - the same code the bounded
            // recalculation job runs for the boundary sets of the windows it recalculates
            int records = EvidenceEmission.emit(EvidenceEmission.longArtifacts(r, boundary, nowMs, policy), MAPPER, nowMs,
                    record -> ctx.output(EVIDENCE, record));
            if (EvidenceThrottle.recordsState(records)) {           // CHG-049 (M2): nothing output, nothing throttled
                lastEvidenceSig.put(r.windowKind, sig);
                lastEvidenceMs.put(r.windowKind, nowMs);
            }
        }

        @Override
        public void open(Configuration parameters) {
            rollingBuffer = getRuntimeContext().getListState(
                    new ListStateDescriptor<>("cplm-rolling-buffer",
                            TypeInformation.of(CplmNormalizedSample.class)));
            peerBuffer = getRuntimeContext().getListState(
                    new ListStateDescriptor<>("cplm-peer-buffer",
                            TypeInformation.of(CplmNormalizedSample.class)));
            nextTimerTs = getRuntimeContext().getState(
                    new ValueStateDescriptor<>("next-timer-ts", Long.class));
            lastEvidenceSig = getRuntimeContext().getMapState(
                    new MapStateDescriptor<>("cplm-evidence-last-sig", String.class, String.class));
            lastEvidenceMs = getRuntimeContext().getMapState(
                    new MapStateDescriptor<>("cplm-evidence-last-ms", String.class, Long.class));
            // CHG-226: a new state name, so a checkpoint or savepoint from an older jar restores with it empty
            coverageFromMs = getRuntimeContext().getState(
                    new ValueStateDescriptor<>("cplm-buffer-coverage-from-ms", Long.class));
            backfillSamplesTooOld = getRuntimeContext().getMetricGroup().counter("backfillSamplesTooOld");
            // CHG-444: a new state name, so a checkpoint or savepoint from an older jar restores with it empty
            memoryHorizonMs = getRuntimeContext().getState(
                    new ValueStateDescriptor<>("cplm-memory-horizon-ms", Long.class));
            lateMarkRecalcs = getRuntimeContext().getMetricGroup().counter("lateMarkRecalcs");
        }

        /**
         * CHG-444: a late live sample (own or a peer's copy) schedules its mark again, see LongLateMarks. Package-private
         * so a test can switch it off and show the loss it prevents (LongRestoreLateMarksTest).
         */
        void scheduleRecalc(Context ctx, long sampleTs) throws Exception {
            if (LongLateMarks.ownMark(sampleTs) > ctx.timerService().currentWatermark()) return;   // not late: no state read
            Long chainNext = nextTimerTs.value();
            if (chainNext == null) return;
            long horizon = LongLateMarks.horizon(memoryHorizonMs.value(), chainNext, BUFFER_RETENTION_MS);
            Long timer = LongLateMarks.recalcTimer(sampleTs, chainNext, ctx.timerService().currentWatermark(), horizon);
            if (timer != null) ctx.timerService().registerEventTimeTimer(timer);
        }

        /** CHG-231: the backfillSamplesTooOld count (read by the tests). */
        long tooOldDropped() {
            return backfillSamplesTooOld == null ? 0 : backfillSamplesTooOld.getCount();
        }

        @Override
        public void processElement(CplmNormalizedSample sample, Context ctx,
                                   Collector<CplmLongDiagnosticsResult> out) throws Exception {
            // CHG-231: a backfilled sample (own or peer copy) already past the memory's horizon (clock - 24 h 10 min)
            // would be evicted at the next mark anyway; buffered, it would move the coverage start back over hours the
            // buffer does not hold. Dropped on arrival and counted. Known limitation: before the first live watermark
            // (a fresh start) the horizon is unknown, so an old sample is still buffered and can move the coverage back
            // until the first mark evicts it - this only affects CHG-226's refill marking ("last stored result").
            if (sample.historical) {
                long clock = ctx.timerService().currentWatermark();
                // clock - retention cannot underflow here: a clock within the retention of Long.MIN_VALUE counts as unknown
                if (clock > Long.MIN_VALUE + BUFFER_RETENTION_MS && sample.eventTsMs < clock - BUFFER_RETENTION_MS) {
                    backfillSamplesTooOld.inc();
                    return;
                }
            }
            if (sample.peerOfLoopId != null) {
                // a peer's sample (live or backfilled): buffered for G13, never a timer trigger (the loop's own cadence drives)
                peerBuffer.add(sample);
                if (!sample.historical) scheduleRecalc(ctx, sample.eventTsMs);    // CHG-444: G13 / pair windows too
                return;
            }
            // Add sample to rolling buffer
            rollingBuffer.add(sample);
            // CHG-226: the buffer's coverage start - the first sample after a fresh start, the oldest buffered one
            // after a restore without it (the buffer is read only then), moved back by a late older sample
            Long stored = coverageFromMs.value();
            long coverage = LongBufferCoverage.afterSample(stored, stored == null ? rollingBuffer.get() : null, sample.eventTsMs);
            if (stored == null || coverage != stored) coverageFromMs.update(coverage);
            // CHG-231: a backfilled sample only fills the memory and never sets a timer, so the backfill alone emits no
            // mark. The next live mark sorts it in, drops a repeated timestamp (CHG-062a) and evicts what passes its horizon.
            if (sample.historical) return;

            // Register the next 15-minute cadence timer if not already set
            Long currentNext = nextTimerTs.value();
            // Align to next 15-minute boundary: ((event_ts / 15min) + 1) * 15min
            long alignedNext = ((sample.eventTsMs / TIMER_INTERVAL_MS) + 1) * TIMER_INTERVAL_MS;

            if (currentNext == null || alignedNext > currentNext) {
                ctx.timerService().registerEventTimeTimer(alignedNext);
                nextTimerTs.update(alignedNext);
            } else {
                scheduleRecalc(ctx, sample.eventTsMs);                          // CHG-444: its mark passed without it
            }
        }

        @Override
        public void onTimer(long timestamp, OnTimerContext ctx,
                            Collector<CplmLongDiagnosticsResult> out) throws Exception {
            if (LongLateMarks.isRecalcTimer(timestamp)) {
                recalculate(LongLateMarks.markOf(timestamp), ctx, out);
                return;
            }
            List<CplmLongDiagnosticsResult> results = evictAndCompute(ctx.getCurrentKey(), timestamp);
            // CHG-444: the memory's horizon, which only moves forward
            Long horizon = memoryHorizonMs.value();
            if (horizon == null || timestamp - BUFFER_RETENTION_MS > horizon) memoryHorizonMs.update(timestamp - BUFFER_RETENTION_MS);
            for (CplmLongDiagnosticsResult r : results) {
                out.collect(r);
                emitEvidence(ctx, r, timestamp);
            }

            // Register the next cadence timer. CRITICAL: skip ahead when the
            // watermark has already moved past it. Stepping strictly +15 min
            // means an event-time gap (a historical backfill, or any idle
            // period) forces one firing per 15 minutes of gap - an 11-day gap
            // is ~1,056 sequential firings, each rescanning the whole 24h
            // buffer. The job then cannot complete a checkpoint, restarts, and
            // replays the same timers forever, so no window past the gap is
            // ever emitted. Jumping to the watermark collapses that to one.
            // CHG-444: a mark skipped here for a loop whose samples were still
            // unread (a restore's backlog) is calculated again when they arrive.
            long next = timestamp + TIMER_INTERVAL_MS;
            long watermark = ctx.timerService().currentWatermark();
            if (watermark >= next) {
                next = ((watermark / TIMER_INTERVAL_MS) + 1) * TIMER_INTERVAL_MS;
            }
            ctx.timerService().registerEventTimeTimer(next);
            nextTimerTs.update(next);
        }

        /**
         * CHG-444: a mark calculated again because late samples of it arrived (LongLateMarks). The slices complete in
         * memory are emitted again - the API keeps the last record per loop, kind and window end - with evidence only
         * for a plant-boundary window (the throttle's state is left alone); the timer chain is not touched.
         */
        private void recalculate(long mark, OnTimerContext ctx, Collector<CplmLongDiagnosticsResult> out) throws Exception {
            Long stored = memoryHorizonMs.value();
            Long chainNext = nextTimerTs.value();
            long horizon = Math.max(mark - BUFFER_RETENTION_MS,
                    LongLateMarks.horizon(stored, chainNext == null ? mark : chainNext, BUFFER_RETENTION_MS));
            List<CplmLongDiagnosticsResult> results = evictAndCompute(ctx.getCurrentKey(), mark);
            // the eviction just applied moves a known horizon; an unknown one stays unknown (its estimate stays valid)
            if (stored != null && mark - BUFFER_RETENTION_MS > stored) memoryHorizonMs.update(mark - BUFFER_RETENTION_MS);
            lateMarkRecalcs.inc();
            for (CplmLongDiagnosticsResult r : results) {
                if (!LongLateMarks.complete(r, horizon)) continue;
                out.collect(r);
                if (policy.boundary(r.windowKind, mark)) {
                    EvidenceEmission.emit(EvidenceEmission.longArtifacts(r, true, mark, policy), MAPPER, mark,
                            record -> ctx.output(EVIDENCE, record));
                }
            }
        }

        /**
         * The memory at {@code timestamp}: evicted at timestamp - 24 h 10 min, a repeated timestamp kept once, then the
         * 4h / 12h / 24h slices (CHG-444: shared by the chain's marks and the re-calculated ones).
         */
        private List<CplmLongDiagnosticsResult> evictAndCompute(String loopId, long timestamp) throws Exception {
            // Evict samples older than timestamp - 24h - 10min cushion
            long evictBefore = timestamp - BUFFER_RETENTION_MS;
            List<CplmNormalizedSample> retained = new ArrayList<>();
            Iterator<CplmNormalizedSample> it = rollingBuffer.get().iterator();
            java.util.Set<Long> seenTs = new java.util.HashSet<>();
            while (it.hasNext()) {
                CplmNormalizedSample s = it.next();
                // CHG-062a: a repeated timestamp (two sources on one feed) is dropped, first kept; the state shrinks too
                if (s.eventTsMs >= evictBefore && seenTs.add(s.eventTsMs)) {
                    retained.add(s);
                }
            }
            rollingBuffer.update(retained);

            // v2.5 (2F.1): the peers' samples over the same retention (LongMarkCalculator groups them by peer)
            List<CplmNormalizedSample> peerRetained = new ArrayList<>();
            java.util.Set<String> seenPeerTs = new java.util.HashSet<>();
            for (CplmNormalizedSample s : peerBuffer.get()) {
                if (s.eventTsMs < evictBefore) continue;
                if (!seenPeerTs.add(s.loopId + "|" + s.eventTsMs)) continue;   // CHG-062a: (peer loop, ts) is unique
                peerRetained.add(s);
            }
            peerBuffer.update(peerRetained);
            // CHG-226: a timer restored from an older jar's state can fire before the loop's next sample
            Long coverage = coverageFromMs.value();
            if (coverage == null) {
                coverage = LongBufferCoverage.oldest(retained);
                if (coverage != null) coverageFromMs.update(coverage);
            }

            // CHG-232: the 4h / 12h / 24h slices are LongMarkCalculator's - the same code the bounded recalculation
            // job runs. The buffer goes in arrival order, as it always did (the engine sorts each slice); the results
            // keep their intermediates, so the evidence is built from them right after each one leaves.
            return LongMarkCalculator.compute(loopId, retained, peerRetained, timestamp, null, coverage);
        }
    }
}
