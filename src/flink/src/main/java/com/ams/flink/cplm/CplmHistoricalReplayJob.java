package com.ams.flink.cplm;

import org.apache.flink.api.common.RuntimeExecutionMode;
import org.apache.flink.api.common.eventtime.WatermarkStrategy;
import org.apache.flink.api.common.serialization.SimpleStringSchema;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.api.connector.source.Boundedness;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.connector.base.DeliveryGuarantee;
import org.apache.flink.connector.kafka.sink.KafkaRecordSerializationSchema;
import org.apache.flink.connector.kafka.sink.KafkaSink;
import org.apache.flink.connector.kafka.source.KafkaSource;
import org.apache.flink.connector.kafka.source.enumerator.initializer.OffsetsInitializer;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.datastream.DataStreamSource;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.streaming.api.functions.windowing.ProcessWindowFunction;
import org.apache.flink.streaming.api.operators.StreamSource;
import org.apache.flink.streaming.api.windowing.assigners.TumblingEventTimeWindows;
import org.apache.flink.streaming.api.windowing.time.Time;
import org.apache.flink.streaming.api.windowing.windows.TimeWindow;
import org.apache.flink.util.Collector;

import java.time.Duration;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.List;

/**
 * Isolated, bounded historical replay for CSV/PI archive imports.
 *
 * <p>The input topic belongs to one replay and is bounded at the offsets that
 * exist when the job starts. This deliberately avoids injecting old event time
 * into the continuously running CPLM jobs. Formula evaluation delegates to the
 * same native {@link CplmGateFusionEngine} used by production.</p>
 */
public final class CplmHistoricalReplayJob {
    private static final ObjectMapper MAPPER = new ObjectMapper();
    static final long EVALUATION_PERIOD_MS = 5_000L;

    private CplmHistoricalReplayJob() {
    }

    /**
     * The historian source declared BOUNDED. {@code env.addSource(SourceFunction)} declares every legacy
     * source CONTINUOUS_UNBOUNDED whatever its run() does, and this job runs in BATCH (its Kafka branch
     * is bounded by offsets), so the JobManager refused every historian-backed run at submit time:
     * "Detected an UNBOUNDED source with the 'execution.runtime-mode' set to 'BATCH'" (Marun 2026-10-03,
     * CHG-036). The public DataStreamSource constructor is the supported way to state the boundedness
     * of a legacy source; BATCH mode takes no checkpoints, so the FLINK-25920 restore loop that bit the
     * announce source in streaming jobs cannot occur here.
     */
    static DataStreamSource<CplmNormalizedSample> historianSource(StreamExecutionEnvironment env,
                                                                   com.ams.flink.cplm.replay.IotDbBoundedSource fn) {
        DataStreamSource<CplmNormalizedSample> s = new DataStreamSource<>(env,
                TypeInformation.of(CplmNormalizedSample.class), new StreamSource<>(env.clean(fn)),
                false, "cplm-historical-iotdb-source", Boundedness.BOUNDED);
        s.uid("cplm-historical-iotdb-source");
        s.setParallelism(1);
        return s;
    }

    /** The first non-empty value among {@code names} in {@code env}, else {@code fallback}. */
    public static String envFirst(java.util.Map<String, String> env, String fallback, String... names) {
        for (String n : names) {
            String v = env.get(n);
            if (v != null && !v.isEmpty()) return v;
        }
        return fallback;
    }

    /**
     * The historian device to read (CHG-036, Marun 2026-10-03): --iotdb-device when cplm-api passes the writer's exact
     * path; else --iotdb-root-prefix, else the LOOP_ROOT_PREFIX env, else the writer's default root.site1.cpm, each
     * joined with the writer's SafeNode loop name. Never the registry --site: that is the UNS hierarchy site (hdpe at
     * Marun), the writer stores loops under its configured prefix (root.site1.cpm), and the mismatch read nothing.
     */
    static String historianDevice(ParameterTool params, java.util.Map<String, String> env, String loopId) {
        String explicit = params.get("iotdb-device", null);
        if (explicit != null && !explicit.isEmpty()) return explicit;
        String prefix = params.get("iotdb-root-prefix", envFirst(env, "root.site1.cpm", "LOOP_ROOT_PREFIX"));
        return com.ams.flink.cplm.replay.IotDbBoundedSource.devicePathFor(prefix, loopId);
    }

    public static void main(String[] args) throws Exception {
        ParameterTool params = ParameterTool.fromArgs(args);
        String brokers = params.get("brokers",
                System.getenv().getOrDefault("KAFKA_BROKERS", "kafka:9092"));
        String inputTopic = params.getRequired("input-topic");
        String outputTopic = params.get("output-topic", "traverse.cpa.clpm.gate.results.v1");
        String loopId = params.getRequired("loop-id");
        String replayId = params.getRequired("replay-id");
        // v2.5 (1G.4, R19): a recomputation names its purpose and its analysis run; isolation in
        // the store is by these columns (plus source), never by topic.
        String purpose = params.get("purpose", "REPLAY");
        String analysisRunId = params.get("analysis-run-id", null);
        // v2.5 (1G.4, NR-056): the support may come from the historian instead of the samples
        // topic - a bounded time range of root.<site>.cpm.<loop> (IotDbBoundedSource).
        String sourceKind = params.get("source", "kafka");
        String iotdbHost = params.get("iotdb-host", System.getenv().getOrDefault("IOTDB_HOST", "ams-iotdb"));
        int iotdbPort = params.getInt("iotdb-port", 6667);
        // CHG-036: the compose files hand every Flink container IOTDB_PASS (what PipelineConfig reads); the
        // older IOTDB_PASSWORD name is still honoured. A plant with a real password failed with 801 before.
        String iotdbUser = params.get("iotdb-user", envFirst(System.getenv(), "root", "IOTDB_USER"));
        String iotdbPassword = params.get("iotdb-password", envFirst(System.getenv(), "root", "IOTDB_PASS", "IOTDB_PASSWORD"));
        String site = params.get("site", "");
        String loopType = params.get("loop-type", null);
        long fromMs = params.getLong("from-ms", 0L);
        long toMs = params.getLong("to-ms", 0L);
        // Registry evidence for G12/G13. The streaming path receives these on the
        // metadata broadcast, which a bounded BATCH job does not consume, so they
        // arrive as arguments instead. They were hardcoded false, which meant a
        // recomputed window could never evaluate G13 even when the same loop's
        // streaming verdict did.
        boolean hasStepTest = params.getBoolean("has-step-test", false);
        boolean hasPeerLinks = params.getBoolean("has-peer-links", false);
        // A replay covers one contiguous slice of history. Epoch-aligned 24h
        // tumbling windows split a noon-to-noon replay into two half-full windows,
        // both of which fail G0 completeness and return INSUFFICIENT_DATA. The
        // offset shifts the window boundary onto the data's own start.
        long windowOffsetMs = params.getLong("window-offset-ms", 0L);
        // v2.5 (3B.3 / 3C.1): a SHADOW run evaluates under a draft bundle; a reconstruction under the original run's bundle
        com.ams.flink.cplm.replay.BoundedBundle bundle = com.ams.flink.cplm.replay.BoundedBundle.fromArgs(
                params.get("bundle-hash", null), params.get("bundle-properties-b64", null));

        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        env.setRuntimeMode(RuntimeExecutionMode.BATCH);
        env.setParallelism(1);

        KafkaSource<String> source = KafkaSource.<String>builder()
                .setBootstrapServers(brokers)
                .setTopics(inputTopic)
                .setGroupId("ams-cplm-historical-" + replayId)
                .setStartingOffsets(OffsetsInitializer.earliest())
                .setBounded(OffsetsInitializer.latest())
                .setValueOnlyDeserializer(new SimpleStringSchema())
                .setProperty("request.timeout.ms", "120000")
                .setProperty("default.api.timeout.ms", "120000")
                .build();

        WatermarkStrategy<CplmNormalizedSample> watermarks = WatermarkStrategy
                .<CplmNormalizedSample>forBoundedOutOfOrderness(Duration.ZERO)
                .withTimestampAssigner((sample, ignored) -> sample.eventTsMs);

        DataStream<CplmNormalizedSample> samples;
        if ("iotdb".equalsIgnoreCase(sourceKind)) {
            if (toMs <= fromMs) throw new IllegalArgumentException("--source iotdb needs --from-ms < --to-ms");
            samples = historianSource(env, new com.ams.flink.cplm.replay.IotDbBoundedSource(
                            iotdbHost, iotdbPort, iotdbUser, iotdbPassword, historianDevice(params, System.getenv(), loopId),
                            site, loopId, loopType, fromMs, toMs));
        } else {
            samples = env
                    .fromSource(source, WatermarkStrategy.noWatermarks(), "cplm-historical-replay-source")
                    .map(CplmNormalizedSample::fromJson)
                    .filter(sample -> sample != null
                            && sample.isValid
                            && loopId.equalsIgnoreCase(sample.loopId));
        }
        final boolean historianAssumed = "iotdb".equalsIgnoreCase(sourceKind);

        // v2.5 (2C.2, NR-057): EVIDENCE_RECONSTRUCTION rebuilds ONE method run's artifacts over exactly
        // its support and emits them under its identity to the evidence topic; no result row is written
        // and the original verdict is never touched.
        String reconstructRun = params.get("reconstruct-method-run", null);
        if (reconstructRun != null && !reconstructRun.isEmpty()) {
            String gate = params.getRequired("reconstruct-gate");
            String windowKind = params.getRequired("reconstruct-window-kind");
            if (toMs <= fromMs) throw new IllegalArgumentException("--reconstruct-method-run needs --from-ms < --to-ms (the run's support)");
            String evidenceTopic = params.get("evidence-topic", com.ams.flink.cplm.contract.CplmTopics.GATE_EVIDENCE);
            com.ams.flink.cplm.replay.EvidenceReconstruction.Target target =
                    new com.ams.flink.cplm.replay.EvidenceReconstruction.Target(reconstructRun, gate, windowKind, fromMs, toMs);
            // the streaming jobs resolve profiles under the registry's broadcast parameter set; so must this run
            java.util.List<String> parameterUpdates = CplmParameterUpdateReader.readParameterUpdates(brokers);
            samples.assignTimestampsAndWatermarks(watermarks)
                    .keyBy(sample -> sample.loopId)
                    .process(new com.ams.flink.cplm.replay.EvidenceReconstruction(target, analysisRunId, parameterUpdates, bundle)
                            .withHealthRecords(CplmParameterUpdateReader.readDeviceIntervals(brokers))    // CHG-306 (H2.5)
                            .withStructures(com.ams.flink.cplm.structure.StructureTimeline.fromB64(params.get("structures-b64", null))))   // CHG-399
                    .name("cplm-evidence-reconstruction")
                    .uid("cplm-evidence-reconstruction")
                    .sinkTo(com.ams.flink.KafkaSinks.keyedByJsonField(brokers, evidenceTopic, com.ams.flink.cplm.evidence.EvidenceKafkaRecords.KEY_FIELD))
                    .name("cplm-evidence-reconstruction-sink")
                    .uid("cplm-evidence-reconstruction-sink")
                    .setParallelism(1);
            env.execute("AMS - CPLM Evidence Reconstruction [" + replayId + "]");
            return;
        }

        // the streaming jobs resolve profiles under the registry's broadcast attributes; so must a replay (3C.1: no static map)
        java.util.List<String> parameterUpdates = CplmParameterUpdateReader.readParameterUpdates(brokers);
        DataStream<String> results = samples
                .assignTimestampsAndWatermarks(watermarks)
                .keyBy(sample -> sample.loopId)
                .window(TumblingEventTimeWindows.of(Time.hours(24), Time.milliseconds(windowOffsetMs)))
                .process(new HistoricalWindowFunction(replayId, hasStepTest, hasPeerLinks, parameterUpdates, bundle)
                        .withHealthRecords(CplmParameterUpdateReader.readDeviceIntervals(brokers))    // CHG-306 (H2.5)
                        .withPairs("iotdb".equalsIgnoreCase(sourceKind) ? com.ams.flink.cplm.replay.ReplayPairSource.fromArgs(   // CHG-347
                                params.get("structures-b64", null), params.get("context-loops-b64", null),
                                historianDevice(params, System.getenv(), loopId),
                                new com.ams.flink.cplm.ondemand.EvaluationSources.IotDbHistorian(iotdbHost, iotdbPort, iotdbUser, iotdbPassword))
                                : null))
                .name("cplm-historical-native-formula")
                .uid("cplm-historical-native-formula")
                // CHG-232: the quality flag is the window function's (only over assumed rows), not every historian run's
                .map(result -> withReplayLineage(result, replayId, historianAssumed ? "iotdb:" + site : inputTopic,
                        purpose, analysisRunId, false))
                .name("cplm-historical-lineage")
                .uid("cplm-historical-lineage");

        results.sinkTo(KafkaSink.<String>builder()
                        .setBootstrapServers(brokers)
                        .setDeliveryGuarantee(DeliveryGuarantee.AT_LEAST_ONCE)
                        .setRecordSerializer(KafkaRecordSerializationSchema.builder()
                                .setTopic(outputTopic)
                                .setValueSerializationSchema(new SimpleStringSchema())
                                .build())
                        .build())
                .name("cplm-historical-gate-sink")
                .uid("cplm-historical-gate-sink")
                .setParallelism(1);

        env.execute("AMS - CPLM Historical Replay [" + replayId + "]");
    }

    static CplmGateResult computeWindow(
            List<CplmNormalizedSample> samples,
            long windowStart,
            long windowEnd) {
        return computeWindow(samples, windowStart, windowEnd, false, false);
    }

    static CplmGateResult computeWindow(
            List<CplmNormalizedSample> samples,
            long windowStart,
            long windowEnd,
            boolean hasStepTest,
            boolean hasPeerLinks) {
        return computeWindow(samples, windowStart, windowEnd, hasStepTest, hasPeerLinks, CplmDynamicsParameterSetSupport.NONE, null);
    }

    static CplmGateResult computeWindow(
            List<CplmNormalizedSample> samples,
            long windowStart,
            long windowEnd,
            boolean hasStepTest,
            boolean hasPeerLinks,
            CplmDynamicsParameterSetSupport.Lookup lookup,
            com.ams.flink.cplm.replay.BoundedBundle bundle) {
        // audit-jobs.md C-F7 (median-period grid) and C-F1 (persistence with an empty history) - both live in
        // WindowEvaluation now (CHG-102 5c), which the on-demand evaluation job shares so the two never drift.
        return WindowEvaluation.evaluate(samples, windowStart, windowEnd, "24h", hasStepTest, hasPeerLinks, lookup, bundle).fused;
    }

    /** Median inter-sample gap of the source events, clamped to [1 s, 60 s]. */
    static long medianPeriodMs(List<CplmNormalizedSample> samples, long fallbackMs) {
        if (samples == null || samples.size() < 3) return fallbackMs;
        List<Long> ts = new ArrayList<>(samples.size());
        for (CplmNormalizedSample s : samples) ts.add(s.eventTsMs);
        ts.sort(Long::compare);
        List<Long> gaps = new ArrayList<>(ts.size() - 1);
        for (int i = 1; i < ts.size(); i++) {
            long g = ts.get(i) - ts.get(i - 1);
            if (g > 0) gaps.add(g);
        }
        if (gaps.isEmpty()) return fallbackMs;
        gaps.sort(Long::compare);
        long median = gaps.get(gaps.size() / 2);
        return Math.max(1_000L, Math.min(60_000L, median));
    }

    /**
     * Materialize exception/compression events onto the design's 5-second
     * evaluation timeline. Source events remain untouched in Kafka/IoTDB; this
     * state-hold view exists only at the native formula boundary.
     */
    static List<CplmNormalizedSample> materializeEvaluationSamples(
            List<CplmNormalizedSample> sourceSamples,
            long windowStart,
            long windowEnd,
            long periodMs) {
        if (sourceSamples == null || sourceSamples.isEmpty() || periodMs <= 0) {
            return new ArrayList<>();
        }

        List<CplmNormalizedSample> ordered = new ArrayList<>(sourceSamples);
        ordered.sort(Comparator.comparingLong(sample -> sample.eventTsMs));
        long firstTs = Math.max(windowStart, ordered.get(0).eventTsMs);
        long lastTs = Math.min(windowEnd - 1, ordered.get(ordered.size() - 1).eventTsMs);
        long firstGridTs = Math.floorDiv(firstTs + periodMs - 1, periodMs) * periodMs;
        long endExclusive = Math.min(windowEnd, lastTs + 1);
        if (firstGridTs >= endExclusive) return new ArrayList<>();

        List<CplmNormalizedSample> materialized = new ArrayList<>(
                (int) Math.min(Integer.MAX_VALUE,
                        Math.max(0L, (endExclusive - firstGridTs + periodMs - 1) / periodMs)));
        int cursor = 0;
        CplmNormalizedSample held = ordered.get(0);
        for (long timestamp = firstGridTs; timestamp < endExclusive; timestamp += periodMs) {
            while (cursor + 1 < ordered.size()
                    && ordered.get(cursor + 1).eventTsMs <= timestamp) {
                held = ordered.get(++cursor);
            }
            if (held.eventTsMs <= timestamp) {
                materialized.add(copyAtTimestamp(held, timestamp));
            }
        }
        return materialized;
    }

    private static CplmNormalizedSample copyAtTimestamp(
            CplmNormalizedSample source,
            long timestamp) {
        CplmNormalizedSample copy = new CplmNormalizedSample();
        copy.loopId = source.loopId;
        copy.eventTsMs = timestamp;
        copy.pv = source.pv;
        copy.sp = source.sp;
        copy.op = source.op;
        copy.vp = source.vp;
        copy.mode = source.mode;
        copy.quality = source.quality;
        copy.isValid = source.isValid;
        copy.invalidReason = source.invalidReason;
        copy.schemaVersion = source.schemaVersion;
        copy.bindingRevision = source.bindingRevision;
        copy.gridSeconds = source.gridSeconds;
        copy.roles = source.roles;
        copy.loopType = source.loopType;
        copy.assetUuid = source.assetUuid;
        copy.dynamicClassOverride = source.dynamicClassOverride;
        copy.resolvedProfile = source.resolvedProfile;
        copy.loopStructure = source.loopStructure;      // CHG-261: carried with the sample
        return copy;
    }

    private static String withReplayLineage(
            CplmGateResult result,
            String replayId,
            String inputTopic,
            String purpose,
            String analysisRunId,
            boolean historianAssumed) throws Exception {
        return withLineage(result, replayId, inputTopic, purpose, analysisRunId, historianAssumed, "flink-historical-replay");
    }

    /** The replay lineage on a fused result; CHG-102 5c: the on-demand evaluation job stamps its own calculation_source. */
    public static String withLineage(
            CplmGateResult result,
            String replayId,
            String inputTopic,
            String purpose,
            String analysisRunId,
            boolean historianAssumed,
            String calculationSource) throws Exception {
        if (historianAssumed && !result.observabilityFlags.contains(com.ams.flink.cplm.replay.IotDbBoundedSource.OBSERVABILITY_FLAG)) {
            result.observabilityFlags.add(com.ams.flink.cplm.replay.IotDbBoundedSource.OBSERVABILITY_FLAG);
        }
        ObjectNode root = (ObjectNode) MAPPER.readTree(result.toJson());
        root.put("replay_id", replayId);
        root.put("calculation_source", calculationSource);
        root.put("replay_input_topic", inputTopic);
        root.put("purpose", purpose == null || purpose.isEmpty() ? "REPLAY" : purpose);
        if (analysisRunId == null || analysisRunId.isEmpty()) root.putNull("analysis_run_id");
        else root.put("analysis_run_id", analysisRunId);
        return MAPPER.writeValueAsString(root);
    }

    static final class HistoricalWindowFunction extends ProcessWindowFunction<
            CplmNormalizedSample, CplmGateResult, String, TimeWindow> {
        private final String replayId;
        private final boolean hasStepTest;
        private final boolean hasPeerLinks;
        private final List<String> parameterUpdates;
        private final com.ams.flink.cplm.replay.BoundedBundle bundle;
        private transient CplmDynamicsParameterSetSupport.MapLookup lookup;
        /** CHG-306 (H2.5): the health context topic's device intervals (none = fused as before H2). */
        private List<String> healthRecords = new ArrayList<>();
        private transient java.util.Map<String, List<com.ams.flink.cplm.health.HealthInterval>> devices;

        HistoricalWindowFunction withHealthRecords(List<String> records) {
            this.healthRecords = records == null ? new ArrayList<>() : new ArrayList<>(records);
            return this;
        }

        /** CHG-347 (Phase 4, 4.4): the cascade context source; null = none (the windows as before Phase 4). */
        private com.ams.flink.cplm.replay.ReplayPairSource pairs;

        HistoricalWindowFunction withPairs(com.ams.flink.cplm.replay.ReplayPairSource pairs) {
            this.pairs = pairs;
            return this;
        }

        HistoricalWindowFunction(String replayId, boolean hasStepTest, boolean hasPeerLinks) {
            this(replayId, hasStepTest, hasPeerLinks, new ArrayList<>(), null);
        }

        HistoricalWindowFunction(String replayId, boolean hasStepTest, boolean hasPeerLinks, List<String> parameterUpdates, com.ams.flink.cplm.replay.BoundedBundle bundle) {
            this.replayId = replayId;
            this.hasStepTest = hasStepTest;
            this.hasPeerLinks = hasPeerLinks;
            this.parameterUpdates = parameterUpdates == null ? new ArrayList<>() : new ArrayList<>(parameterUpdates);
            this.bundle = bundle;
        }

        @Override
        public void open(org.apache.flink.configuration.Configuration parameters) {
            lookup = CplmParameterUpdateReader.lookupFrom(parameterUpdates);
            devices = com.ams.flink.cplm.health.HealthHistory.devices(healthRecords);
        }

        @Override
        public void process(
                String loopId,
                Context context,
                Iterable<CplmNormalizedSample> elements,
                Collector<CplmGateResult> out) throws Exception {
            List<CplmNormalizedSample> samples = new ArrayList<>();
            for (CplmNormalizedSample sample : elements) {
                if (sample != null
                        && sample.eventTsMs >= context.window().getStart()
                        && sample.eventTsMs < context.window().getEnd()) {
                    samples.add(sample);
                }
            }
            if (!samples.isEmpty()) {
                CplmGateResult result = WindowEvaluation.evaluate(samples, context.window().getStart(), context.window().getEnd(),
                        "24h", hasStepTest, hasPeerLinks, lookup, bundle,
                        com.ams.flink.cplm.health.HealthHistory.timeline(loopId, lookup, devices),   // CHG-306
                        pairs == null ? null : pairs.context(loopId, context.window().getStart(), context.window().getEnd(), lookup)).fused;
                stampQualityAssumption(result, samples);                 // CHG-232: only over rows without a stored quality
                out.collect(result);
            }
        }

        @Override
        public String toString() {
            return "HistoricalWindowFunction{" + replayId + '}';
        }
    }

    /**
     * CHG-232: the historian stores quality now, so a window carries HISTORIAN_QUALITY_ASSUMED only when one of its rows
     * had none (a device without the measurement, or a row older than it) - see IotDbBoundedSource.
     */
    static void stampQualityAssumption(CplmGateResult result, List<CplmNormalizedSample> samples) {
        String flag = com.ams.flink.cplm.replay.IotDbBoundedSource.OBSERVABILITY_FLAG;
        if (com.ams.flink.cplm.replay.IotDbBoundedSource.qualityAssumed(samples) && !result.observabilityFlags.contains(flag)) {
            result.observabilityFlags.add(flag);
        }
    }
}
