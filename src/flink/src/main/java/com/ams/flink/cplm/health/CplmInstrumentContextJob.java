package com.ams.flink.cplm.health;

import com.ams.flink.cplm.CplmJobConfig;
import com.ams.flink.cplm.CplmKafkaSink;
import com.ams.flink.cplm.contract.CplmTopics;
import org.apache.flink.api.common.eventtime.WatermarkStrategy;
import org.apache.flink.api.common.serialization.SimpleStringSchema;
import org.apache.flink.api.common.state.MapStateDescriptor;
import org.apache.flink.api.common.state.ValueState;
import org.apache.flink.api.common.state.ValueStateDescriptor;
import org.apache.flink.api.common.typeinfo.BasicTypeInfo;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.connector.kafka.source.KafkaSource;
import org.apache.flink.connector.kafka.source.enumerator.initializer.OffsetsInitializer;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.streaming.api.CheckpointingMode;
import org.apache.flink.streaming.api.datastream.BroadcastStream;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.environment.CheckpointConfig;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.streaming.api.functions.co.KeyedBroadcastProcessFunction;
import org.apache.flink.util.Collector;
import org.apache.kafka.common.TopicPartition;

import java.util.ArrayList;
import java.util.List;
import java.util.Map;

/**
 * v2.5 Task 1H.4 (spec v6 §4.5-4.6): {@code AMS - CPLM Instrument Context Engine}.
 *
 * <p>Consumes the gateway-validated Instrumental health records
 * (traverse.cpa.instrument.health.v1, keyed by device), keeps one {@link DeviceStateMachine} per
 * device, and publishes on traverse.cpa.context.instrument-health.v1 (compacted by context_key):
 * every device status interval (DEVICE_INTERVAL) and, for each loop signal bound to the device
 * as of the interval (bindings arrive on the metadata topic under {@code cplm.loop.binding}),
 * the signal's eligibility under the §4.6 policy (LOOP_CONTEXT). Source availability rides the
 * same control plane: OFFLINE closes the device intervals of that source. Freshness is a
 * processing-time timer per device. Absence of a binding is published as NOT_CONFIGURED.
 */
public final class CplmInstrumentContextJob {
    static final MapStateDescriptor<String, String> CONTROL_STATE =
            new MapStateDescriptor<>("cplm-health-control", BasicTypeInfo.STRING_TYPE_INFO, BasicTypeInfo.STRING_TYPE_INFO);

    private CplmInstrumentContextJob() {
    }

    public static void main(String[] args) throws Exception {
        CplmJobConfig base = CplmJobConfig.fromArgs(args);
        CplmJobConfig cfg = base.forJob("AMS - CPLM Instrument Context Engine", "-health", null);
        final String healthTopic = argOr(args, "--health-topic", CplmTopics.INSTRUMENT_HEALTH);
        final String contextTopic = argOr(args, "--context-topic", CplmTopics.INSTRUMENT_HEALTH_CONTEXT);
        final String metadataTopic = argOr(args, "--metadata-topic", CplmTopics.METADATA_UPDATES);
        final long siteMinFreshnessMs = Long.parseLong(argOr(args, "--site-min-freshness-s", "120")) * 1000L;
        final long timerMs = Long.parseLong(argOr(args, "--freshness-timer-s", "60")) * 1000L;
        // CHG-300 (H1 hook 2): producers whose feed sends changes only - no freshness expiry, ordered by observed time
        final List<String> changeOnly = java.util.Arrays.asList(argOr(args, "--change-only-producers", DeviceStateMachine.PRM_PRODUCER).split(","));

        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        env.enableCheckpointing(300_000, CheckpointingMode.EXACTLY_ONCE);
        env.getCheckpointConfig().setMinPauseBetweenCheckpoints(120_000);
        env.getCheckpointConfig().setExternalizedCheckpointCleanup(CheckpointConfig.ExternalizedCheckpointCleanup.RETAIN_ON_CANCELLATION);

        // The plant keeps the health topic 3 d (migration/kafka/topics.txt), and PRM sends changes only: after a start
        // without a checkpoint, POST /api/v1/cpm/instruments/reseed-engine re-sends every device's last state (CHG-307).
        KafkaSource<String> health = KafkaSource.<String>builder()
                .setBootstrapServers(cfg.brokers)
                .setTopics(healthTopic)
                .setGroupId(cfg.consumerGroupId)
                .setStartingOffsets(OffsetsInitializer.committedOffsets(org.apache.kafka.clients.consumer.OffsetResetStrategy.EARLIEST))
                .setValueOnlyDeserializer(new SimpleStringSchema())
                .build();
        DataStream<String> healthRaw = env.fromSource(health, WatermarkStrategy.noWatermarks(), "cplm-health-source")
                .name("cplm-health-source").uid("cplm-health-source");
        // Two identical method references (Objects::nonNull) in one job class deserialize into the
        // SAME lambda on the TaskManager ($deserializeLambda$ ignores the instantiated type), so the
        // bindings filter ran the HealthObservation-typed one -> ClassCastException. Distinct lambdas.
        DataStream<HealthObservation> observations = healthRaw
                .map(HealthObservation::fromJson)
                .filter(o -> o != null)
                .name("cplm-health-parse").uid("cplm-health-parse");

        // Control plane: loop bindings (compacted metadata topic) + source availability, broadcast to every device.
        KafkaSource<String> metadata = KafkaSource.<String>builder()
                .setBootstrapServers(cfg.brokers)
                .setTopics(metadataTopic)
                .setGroupId(cfg.consumerGroupId + "-bindings")
                .setStartingOffsets(OffsetsInitializer.earliest())
                .setValueOnlyDeserializer(new SimpleStringSchema())
                .build();
        DataStream<String> bindings = env.fromSource(metadata, WatermarkStrategy.noWatermarks(), "cplm-health-bindings-source")
                .name("cplm-health-bindings-source").uid("cplm-health-bindings-source")
                .map(LoopBindings::fromMetadataEnvelope)
                .filter(lb -> lb != null)
                .map(lb -> "B" + lb.toJson())
                .name("cplm-health-bindings-parse").uid("cplm-health-bindings-parse");
        DataStream<String> availability = healthRaw
                .filter(s -> s.contains("\"SOURCE_AVAILABILITY\""))
                .map(s -> "A" + s)
                .name("cplm-health-availability").uid("cplm-health-availability");
        BroadcastStream<String> control = bindings.union(availability).broadcast(CONTROL_STATE);

        DataStream<String> contexts = observations
                .filter(o -> !o.isAvailability())
                .keyBy(HealthObservation::deviceKey)
                .connect(control)
                .process(new ContextFn(siteMinFreshnessMs, timerMs, changeOnly))
                .name("cplm-instrument-context").uid("cplm-instrument-context");

        CplmKafkaSink.attachKeyed(contexts, cfg, contextTopic, "cplm-instrument-context-sink", LoopHealthContext.KEY_FIELD);
        // v2.5 (3A.2): announce what this job can be configured with (readable property ids, catalogue hash,
        // compiled capacity) on the gate-config ACK topic at every start - capability from the RUNNING job
        com.ams.flink.cplm.config.CapabilityRecord.announce(env, cfg, cfg.jobName, args);
        env.execute(cfg.jobName);
    }

    private static String argOr(String[] args, String name, String def) {
        for (int i = 0; i + 1 < args.length; i++) if (name.equals(args[i])) return args[i + 1];
        return def;
    }

    /** One DeviceStateMachine per device; bindings and availability from the broadcast control plane. */
    static final class ContextFn extends KeyedBroadcastProcessFunction<String, HealthObservation, String, String> {
        private static final long serialVersionUID = 1L;
        private static final ObjectMapper MAPPER = new ObjectMapper();
        /**
         * CHG-300: the machine class gained fields (per-diagnostic flags, the PRM rule), and it is a Kryo-serialized
         * generic type, so it lives under a NEW state name; the pre-H2 state is never read (RocksDB reads lazily).
         * At the plant that state is empty (no health source ever ran); elsewhere POST reseed-engine refills it.
         */
        static final String MACHINE_STATE = "cplm-device-machine-v2";
        private final long siteMinFreshnessMs;
        private final long timerMs;
        private final List<String> changeOnlyProducers;
        private transient ValueState<DeviceStateMachine> machineState;
        private transient ValueState<String> sourceKeyState;
        private transient ValueState<Long> timerState;

        ContextFn(long siteMinFreshnessMs, long timerMs) {
            this(siteMinFreshnessMs, timerMs, java.util.Collections.singletonList(DeviceStateMachine.PRM_PRODUCER));
        }

        ContextFn(long siteMinFreshnessMs, long timerMs, List<String> changeOnlyProducers) {
            this.siteMinFreshnessMs = siteMinFreshnessMs;
            this.timerMs = timerMs;
            this.changeOnlyProducers = new ArrayList<>(changeOnlyProducers);
        }

        private static ValueStateDescriptor<DeviceStateMachine> machineDescriptor() {
            return new ValueStateDescriptor<>(MACHINE_STATE, TypeInformation.of(DeviceStateMachine.class));
        }

        @Override
        public void open(Configuration parameters) {
            machineState = getRuntimeContext().getState(machineDescriptor());
            sourceKeyState = getRuntimeContext().getState(new ValueStateDescriptor<>("cplm-device-source", BasicTypeInfo.STRING_TYPE_INFO));
            timerState = getRuntimeContext().getState(new ValueStateDescriptor<>("cplm-device-timer", BasicTypeInfo.LONG_TYPE_INFO));
        }

        @Override
        public void processElement(HealthObservation o, ReadOnlyContext ctx, Collector<String> out) throws Exception {
            DeviceStateMachine m = machineState.value();
            if (m == null) m = new DeviceStateMachine(siteMinFreshnessMs, changeOnlyProducers);
            long now = ctx.timerService().currentProcessingTime();
            List<DeviceStateMachine.Transition> transitions = m.apply(o, now);
            machineState.update(m);
            sourceKeyState.update(o.tenantId + "|" + o.site + "|" + o.sourceId);
            emit(transitions, ctx.getBroadcastState(CONTROL_STATE).immutableEntries(), now, out);
            if (timerState.value() == null) {
                long t = now + timerMs;
                ctx.timerService().registerProcessingTimeTimer(t);
                timerState.update(t);
            }
        }

        @Override
        public void onTimer(long timestamp, OnTimerContext ctx, Collector<String> out) throws Exception {
            DeviceStateMachine m = machineState.value();
            if (m != null) {
                List<DeviceStateMachine.Transition> transitions = m.onTimer(timestamp);
                if (!transitions.isEmpty()) {
                    machineState.update(m);
                    emit(transitions, ctx.getBroadcastState(CONTROL_STATE).immutableEntries(), timestamp, out);
                }
            }
            long t = timestamp + timerMs;
            ctx.timerService().registerProcessingTimeTimer(t);
            timerState.update(t);
        }

        @Override
        public void processBroadcastElement(String value, Context ctx, Collector<String> out) throws Exception {
            if (value.isEmpty()) return;
            char tag = value.charAt(0);
            String json = value.substring(1);
            long now = ctx.currentProcessingTime();
            if (tag == 'B') {
                LoopBindings lb = LoopBindings.fromStateJson(json);
                if (lb == null || lb.loopId.isEmpty()) return;
                ctx.getBroadcastState(CONTROL_STATE).put("binding:" + lb.loopId, json);
                if (lb.bindings.isEmpty()) {
                    out.collect(LoopHealthContext.notConfigured(MAPPER, lb, "PV", now));
                    return;
                }
                // CHG-301 (fault 4): every lane of the loop again, from its device's current interval clipped to the
                // binding - an ended binding's lane ends where the link ended, a new device starts at its link (or reads
                // NOT_CHECKED until it reports). The records carry the current switch.
                final List<String> records = new ArrayList<>();
                final java.util.Set<String> seen = new java.util.HashSet<>();
                ctx.applyToKeyedState(machineDescriptor(), (key, state) -> {
                    DeviceStateMachine m = state.value();
                    if (m == null || m.current() == null) return;
                    HealthInterval cur = m.current();
                    for (LoopBindings.Binding b : lb.bindings) {
                        if (!b.deviceId.equals(cur.deviceId)) continue;
                        seen.add(b.bindingId);
                        String r = LoopHealthContext.lane(MAPPER, lb, b, cur, "BINDING", now);
                        if (r != null) records.add(r);
                    }
                });
                for (LoopBindings.Binding b : lb.bindings) {
                    if (seen.contains(b.bindingId)) continue;
                    String r = LoopHealthContext.lane(MAPPER, lb, b, null, "BINDING", now);
                    if (r != null) records.add(r);
                }
                for (String r : records) out.collect(r);
            } else if (tag == 'A') {
                HealthObservation av = HealthObservation.fromJson(json);
                if (av == null || !av.isAvailability()) return;
                String sourceKey = av.tenantId + "|" + av.site + "|" + av.sourceId;
                ctx.getBroadcastState(CONTROL_STATE).put("availability:" + sourceKey, av.availabilityState + "@" + av.sinceMs);
                if (!"OFFLINE".equals(av.availabilityState)) return;
                final long at = av.sinceMs > 0 ? av.sinceMs : now;
                final List<String> records = new ArrayList<>();
                final Iterable<Map.Entry<String, String>> control = ctx.getBroadcastState(CONTROL_STATE).immutableEntries();
                ctx.applyToKeyedState(machineDescriptor(),
                        (key, state) -> {
                            DeviceStateMachine m = state.value();
                            if (m == null || m.current() == null) return;
                            // the device belongs to this source when its key carries the same tenant|site prefix
                            // and its intervals came from that source (sourceKeyState is keyed; compare by prefix here)
                            if (!key.startsWith(av.tenantId + "|" + av.site + "|")) return;
                            List<DeviceStateMachine.Transition> t = m.sourceOffline(at);
                            if (t.isEmpty()) return;
                            state.update(m);
                            records.addAll(render(t, control, now));
                        });
                for (String r : records) out.collect(r);
            }
        }

        private void emit(List<DeviceStateMachine.Transition> transitions, Iterable<Map.Entry<String, String>> control,
                          long now, Collector<String> out) {
            for (String r : render(transitions, control, now)) out.collect(r);
        }

        private static List<String> render(List<DeviceStateMachine.Transition> transitions, Iterable<Map.Entry<String, String>> control, long now) {
            List<String> out = new ArrayList<>();
            for (DeviceStateMachine.Transition t : transitions) {
                out.add(LoopHealthContext.deviceInterval(MAPPER, t.interval, t.kind, now));
                // CLOSE is rendered for the loops too: the mirror's loop_health_context row (keyed by
                // loop/role/from/revision) only gets its to_at from a record that carries the closed interval.
                long at = t.interval.toMs == null ? now : Math.max(t.interval.fromMs, t.interval.toMs - 1);
                for (Map.Entry<String, String> e : control) {
                    if (!e.getKey().startsWith("binding:")) continue;
                    LoopBindings lb = LoopBindings.fromStateJson(e.getValue());
                    if (lb == null) continue;
                    out.addAll(lanesFor(lb, t, at, now));
                }
            }
            return out;
        }

        /**
         * CHG-301: the lanes one device transition reaches. Every binding of the device whose validity overlaps the
         * interval gets the interval clipped to it (so an ended link's lane ends with the link, fault 4). A REVISION is a
         * separate record (its own from/revision key), never the live state (fault 5).
         */
        static List<String> lanesFor(LoopBindings lb, DeviceStateMachine.Transition t, long at, long now) {
            List<String> out = new ArrayList<>();
            for (LoopBindings.Binding b : lb.bindings) {
                if (!b.deviceId.equals(t.interval.deviceId)) continue;
                String r = LoopHealthContext.lane(MAPPER, lb, b, t.interval, t.kind, now);
                if (r != null) out.add(r);
            }
            return out;
        }
    }
}
