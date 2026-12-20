package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmIngestPipeline;
import com.ams.flink.cplm.CplmJobConfig;
import com.ams.flink.cplm.CplmKafkaSink;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.contract.CplmTopics;
import com.ams.flink.cplm.evidence.EvidenceArtifact;
import com.ams.flink.cplm.evidence.EvidenceKafkaRecords;
import com.ams.flink.cplm.health.HealthTimeline;
import com.ams.flink.cplm.health.LoopHealthContextRecord;
import com.ams.flink.cplm.response.cascade.CascadePartnerFanout;
import com.ams.flink.cplm.response.cascade.CascadeResponseContext;
import com.ams.flink.cplm.response.cascade.CascadeResponseStep;
import com.ams.flink.cplm.response.cascade.PairModelNote;
import com.ams.flink.cplm.response.cascade.PairResponseFunction;
import com.ams.flink.cplm.response.cascade.PartnerTrack;
import com.ams.flink.cplm.response.cascade.TypeHoldout;
import com.ams.flink.cplm.response.cascade.TypeResponseContext;
import com.ams.flink.cplm.response.cascade.TypeResponseStep;
import com.ams.flink.cplm.response.controller.ControllerSnapshot;
import com.ams.flink.cplm.response.metrics.EventDataset;
import com.ams.flink.cplm.response.model.ModelFamily;
import org.apache.flink.api.common.eventtime.WatermarkStrategy;
import org.apache.flink.api.common.serialization.SimpleStringSchema;
import org.apache.flink.api.common.state.MapState;
import org.apache.flink.api.common.state.MapStateDescriptor;
import org.apache.flink.api.common.state.ValueState;
import org.apache.flink.api.common.state.ValueStateDescriptor;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.connector.kafka.source.KafkaSource;
import org.apache.flink.connector.kafka.source.enumerator.initializer.OffsetsInitializer;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.datastream.SingleOutputStreamOperator;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.streaming.api.functions.KeyedProcessFunction;
import org.apache.flink.util.Collector;
import org.apache.flink.util.OutputTag;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

/**
 * v2.5 Task 2B.1 (spec §2, R01, R11): the G12 system-response job. One {@link ResponseCapture}
 * per loop in keyed state detects events and closes captures; each closed capture is evaluated
 * in place by {@link ResponseEvaluator} (Flink processes one key at a time, so per-loop
 * concurrency is one by construction; CHG-075: the fit budget is a deadline the fit honours - a slow
 * fit stops at fitBudgetMs and censors BUDGET_EXCEEDED, it no longer runs to the end before being
 * judged). Results go to
 * {@code traverse.cpa.clpm.response.results.v1} keyed by loop_id; evidence records ride a side
 * output to the gate-evidence topic keyed by method_run_id, exactly like the long job.
 * The previous COMPLETE event of a loop is held as the independent validation holdout.
 */
public final class CplmResponseAnalysisJob {
    public static final String JOB_NAME = "AMS - CPLM Response Engine";

    private CplmResponseAnalysisJob() {}

    public static void main(String[] args) throws Exception {
        CplmJobConfig base = CplmJobConfig.fromArgs(args);
        String resultsTopic = argOr(args, "response-topic", CplmTopics.RESPONSE_RESULTS);
        String evidenceTopic = argOr(args, "evidence-topic", CplmTopics.GATE_EVIDENCE);
        String purpose = argOr(args, "purpose", "LIVE");
        String analysisRunId = argOr(args, "analysis-run-id", "");
        CplmJobConfig cfg = base.forJob(JOB_NAME, "-response", resultsTopic);
        ResponseJobConfig rcfg = ResponseJobConfig.fromArgs(args);

        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        configureCheckpointing(env);

        DataStream<CplmNormalizedSample> normalized = CplmIngestPipeline.build(env, cfg, "cplm-response-source");
        // CHG-290 (loop types Phase 3): a cascade member's samples also reach its partner's key (a loop in no cascade passes
        // through as it is), so the master sees the slave's mode and the slave the master's
        // CHG-308 (H2 section 9): the loop's instrument health joins the capture, so an event taken while its PV transmitter or a
        // valve positioner is failed / in a function check never teaches a model (ENFORCE) or is noted (WATCH). The topic is
        // compacted and small: every start reads it from the beginning, as the fusion job does.
        String healthContextTopic = argOr(args, "health-context-topic", CplmTopics.INSTRUMENT_HEALTH_CONTEXT);
        KafkaSource<String> healthSource = KafkaSource.<String>builder()
                .setBootstrapServers(cfg.brokers)
                .setTopics(healthContextTopic)
                .setGroupId(cfg.consumerGroupId + "-health-in")
                .setStartingOffsets(OffsetsInitializer.earliest())
                .setValueOnlyDeserializer(new SimpleStringSchema())
                .build();
        DataStream<LoopHealthContextRecord> health = env
                .fromSource(healthSource, WatermarkStrategy.noWatermarks(), "cplm-response-health-source")
                .map(LoopHealthContextRecord::fromJson)
                .filter(h -> h != null && h.loopId != null && !h.loopId.isEmpty())
                .name("cplm-response-health-parse")
                .uid("cplm-response-health-parse");
        SingleOutputStreamOperator<String> results = normalized
                .flatMap(new CascadePartnerFanout())
                .name("cplm-response-partner-fanout")
                .uid("cplm-response-partner-fanout")
                .keyBy(CascadePartnerFanout::key)
                .connect(health.keyBy(h -> h.loopId))
                .process(new ResponseHealthProcess(rcfg, purpose, analysisRunId))
                .name("cplm-response-capture-evaluate")
                .uid("cplm-response-capture-evaluate");
        // CHG-292: the pair stage - each cascade's two models, the model-based speed ratio - next to the results
        DataStream<String> pairs = results.getSideOutput(ResponseProcessFunction.PAIR_NOTES)
                .keyBy(n -> n.structureId)
                .process(new PairResponseFunction())
                .name("cplm-response-cascade-pair")
                .uid("cplm-response-cascade-pair");

        CplmKafkaSink.attachKeyed(results.getSideOutput(ResponseProcessFunction.EVIDENCE), cfg, evidenceTopic, "cplm-response-evidence-sink", EvidenceKafkaRecords.KEY_FIELD);
        CplmKafkaSink.attachKeyed(results.union(pairs), cfg, resultsTopic, "cplm-response-sink", "loop_id");
        // v2.5 (3A.2): announce what this job can be configured with (readable property ids, catalogue hash,
        // compiled capacity) on the gate-config ACK topic at every start - capability from the RUNNING job
        com.ams.flink.cplm.config.CapabilityRecord.announce(env, cfg, cfg.jobName, args);
        env.execute(cfg.jobName);
    }

    /**
     * CHG-075 (lab 2026-10-06/07): zero tolerated failures + aligned barriers + RETAIN meant one busy evaluation
     * expired the checkpoint and failed the job. Same busy-tolerant settings as the Short job (CHG-038/039),
     * keeping this job's 5 min cadence.
     */
    static void configureCheckpointing(StreamExecutionEnvironment env) {
        com.ams.flink.cplm.CplmCheckpointing.configureBusyTolerant(env, 300_000, 120_000);
    }

    /** Keyed wrapper: capture state + the loop's holdout, checkpointed; evaluation inline. */
    public static class ResponseProcessFunction extends KeyedProcessFunction<String, CplmNormalizedSample, String> {
        private static final org.slf4j.Logger LOG = org.slf4j.LoggerFactory.getLogger(ResponseProcessFunction.class);
        static final OutputTag<String> EVIDENCE = new OutputTag<String>("cplm-response-evidence") {
        };
        /** CHG-292: the models of cascade members, for the pair stage. */
        static final OutputTag<PairModelNote> PAIR_NOTES = new OutputTag<PairModelNote>("cplm-response-cascade-notes") {
        };
        private static final ObjectMapper MAPPER = new ObjectMapper();
        private final ResponseJobConfig cfg;
        private final String purpose, analysisRunId;
        private transient ValueState<ResponseCapture> capture;
        private transient ValueState<EventDataset> holdout;
        private transient ValueState<Double> holdoutU0;
        // CHG-290 / CHG-291 (loop types Phase 3): written only for a cascade member - a standalone loop never has either
        private transient ValueState<PartnerTrack> partner;
        private transient ValueState<CascadeResponseContext> cascadeContext;
        // CHG-365 (loop types Phase 5): written only for a ratio / split range / override / feedforward loop
        private transient ValueState<TypeResponseContext> typeContext;
        private transient MapState<String, TypeHoldout> sideHoldout;
        /** CHG-308: the loop's H2 health lanes (one entry per lane interval); empty unless a device is linked. */
        private transient MapState<String, LoopHealthContextRecord> health;
        private transient ResponseEvaluator evaluator;
        private transient java.util.Map<String, ResponseEvaluator> bundleEvaluators;
        // review I1/I2 (2026-09-25): what the capture dropped, and how often a loop's capture had to be reset
        private transient org.apache.flink.metrics.Counter droppedDuplicate, droppedLate, captureReset;

        public ResponseProcessFunction(ResponseJobConfig cfg, String purpose, String analysisRunId) {
            this.cfg = cfg;
            this.purpose = purpose;
            this.analysisRunId = analysisRunId;
        }

        @Override
        public void open(Configuration parameters) {
            capture = getRuntimeContext().getState(new ValueStateDescriptor<>("responseCapture", TypeInformation.of(ResponseCapture.class)));
            holdout = getRuntimeContext().getState(new ValueStateDescriptor<>("responseHoldout", TypeInformation.of(EventDataset.class)));
            holdoutU0 = getRuntimeContext().getState(new ValueStateDescriptor<>("responseHoldoutU0", Double.class));
            partner = getRuntimeContext().getState(new ValueStateDescriptor<>("responseCascadePartner", TypeInformation.of(PartnerTrack.class)));
            cascadeContext = getRuntimeContext().getState(new ValueStateDescriptor<>("responseCascadeContext",
                    TypeInformation.of(CascadeResponseContext.class)));
            typeContext = getRuntimeContext().getState(new ValueStateDescriptor<>("responseTypeContext", TypeInformation.of(TypeResponseContext.class)));
            sideHoldout = getRuntimeContext().getMapState(new MapStateDescriptor<>("responseSideHoldout",
                    TypeInformation.of(String.class), TypeInformation.of(TypeHoldout.class)));
            health = getRuntimeContext().getMapState(new MapStateDescriptor<>("responseHealth",
                    TypeInformation.of(String.class), TypeInformation.of(LoopHealthContextRecord.class)));
            evaluator = new ResponseEvaluator(cfg);
            org.apache.flink.metrics.MetricGroup mg = getRuntimeContext().getMetricGroup();
            droppedDuplicate = mg.counter("response_samples_dropped_duplicate");
            droppedLate = mg.counter("response_samples_dropped_late");
            captureReset = mg.counter("response_capture_reset");
        }

        /**
         * v2.5 (3C.1): the settings for this loop under the bundle its profile carries - pinned for a
         * capture in flight (G12 pins at event start), taken over between events. CHG-204: the same for the
         * loop's declared ranges - an open event keeps its settings until it closes; a range edit takes over
         * between events.
         */
        ResponseCapture captureFor(CplmNormalizedSample s, ResponseCapture current) {
            if (current != null && !current.idle()) return current;
            String hash = s.resolvedProfile == null ? null : s.resolvedProfile.bundleHash;
            String currentHash = current == null ? null : current.config().governingBundleHash;
            boolean sameBundle = hash == null ? currentHash == null : hash.equals(currentHash);
            // no copy per sample: the ranges are compared directly; the settings are built only when a capture is replaced
            if (current != null && sameBundle && current.config().sameRangesAs(s.resolvedProfile)) return current;
            ResponseJobConfig settings = (hash == null ? cfg : cfg.underBundle(hash, s.resolvedProfile.bundleResponseValues))
                    .withProfileRanges(s.resolvedProfile);
            ResponseCapture next = new ResponseCapture(s.loopId, settings);
            next.inheritTuning(current);                                         // CHG-212: the tuning history outlives the settings
            return next;
        }

        /**
         * One evaluator per distinct settings. Final review I1 (CHG-204/207): keyed by the settings' own hash - the one the capture
         * names its event with, which covers the OP range and the region too - so a result always names the settings that ran; the
         * job-default evaluator only for settings with the job defaults' hash. The PV span stays in the key: under a governed bundle
         * the hash is the bundle's and does not cover it, and the evaluator scales its bands with it.
         */
        ResponseEvaluator evaluatorFor(ResponseJobConfig settings) {
            String hash = settings.bundleHash();
            if (hash.equals(cfg.bundleHash())) {
                if (evaluator == null) evaluator = new ResponseEvaluator(cfg);          // open() builds it; lazily outside the runtime
                return evaluator;
            }
            if (bundleEvaluators == null) bundleEvaluators = new java.util.HashMap<>();
            return bundleEvaluators.computeIfAbsent(hash + "|" + settings.pvSpanEu, h -> new ResponseEvaluator(settings));
        }

        /** CHG-308: where a step's side records go (the one-input and the health-joined operator give their own context). */
        interface Side {
            void evidence(String record);

            void pairNote(PairModelNote note);
        }

        @Override
        public void processElement(CplmNormalizedSample s, Context ctx, Collector<String> out) throws Exception {
            step(s, ctx.timerService().currentProcessingTime(), out, new Side() {
                @Override
                public void evidence(String record) {
                    ctx.output(EVIDENCE, record);
                }

                @Override
                public void pairNote(PairModelNote note) {
                    ctx.output(PAIR_NOTES, note);
                }
            });
        }

        /**
         * CHG-308: one record of the instrument-health context topic for this loop (the health-joined operator,
         * {@link ResponseHealthProcess}). Only H2 lane records are kept (keyed one per lane interval, as the fusion job keeps
         * them); a record written before H2 changes nothing here (the Response job had no health before).
         */
        void onHealthRecord(LoopHealthContextRecord r) throws Exception {
            if (r == null || !r.isH2() || r.role == null || r.role.isEmpty()) return;
            health.put(HealthTimeline.stateKey(r), r);
        }

        /** CHG-308: the loop's H2 health timeline at {@code atMs} (expired lanes dropped); null when none was ever received. */
        HealthTimeline healthAt(long atMs) throws Exception {
            if (health == null || health.isEmpty()) return null;
            java.util.List<LoopHealthContextRecord> kept = new java.util.ArrayList<>();
            java.util.List<String> expired = new java.util.ArrayList<>();
            for (java.util.Map.Entry<String, LoopHealthContextRecord> e : health.entries()) {
                if (HealthTimeline.expired(e.getValue(), atMs)) expired.add(e.getKey()); else kept.add(e.getValue());
            }
            for (String k : expired) health.remove(k);
            return kept.isEmpty() ? null : HealthTimeline.of(kept);
        }

        void step(CplmNormalizedSample s, long nowMs, Collector<String> out, Side side) throws Exception {
            if (s.peerOfLoopId != null) {                                       // CHG-290: a cascade partner's sample
                PartnerTrack t = partner.value();
                if (t == null) t = new PartnerTrack();
                t.add(s);
                partner.update(t);
                // CHG-447: a late copy showing the cascade not closed inside the master's open event censors it on the next own sample
                CascadeResponseContext lc = cascadeContext.value();
                if (CascadeResponseStep.onPartnerSample(s, lc)) cascadeContext.update(lc);
                return;
            }
            ResponseCapture c = captureFor(s, capture.value());
            ResponseJobConfig cfg = c.config();
            // VP is the applied input only while it is evidence: a held positioner value past vp_max_age_s
            // is not (spec §2.7) - presence alone froze u_applied on the lab and hid every OP step
            boolean vpUsable = s.vpEligible(cfg.vpMaxAgeS);
            long dup0 = c.droppedDuplicate, late0 = c.droppedLate;
            HealthTimeline ht = healthAt(s.eventTsMs);
            ResponseHealthGate.beforeSample(c, ht, s.eventTsMs / 1000.0);          // CHG-308: ENFORCE only; else no change
            java.util.List<CascadeResponseStep.Stamped> closedNow;
            CascadeResponseContext cc = cascadeContext.value();
            boolean member = CascadeResponseStep.applies(s, cc);
            TypeResponseContext tc = member ? null : typeContext.value();
            boolean typed = !member && TypeResponseStep.applies(s, tc);        // CHG-365: a cascade member keeps the cascade path
            try {
                if (typed) {
                    if (tc == null) tc = new TypeResponseContext();
                    closedNow = TypeResponseStep.onSample(c, s, vpUsable, tc, cfg);
                } else if (!member) {
                    closedNow = CascadeResponseStep.unstamped(c.onSample(s, vpUsable));        // a standalone loop: as before
                } else {
                    if (cc == null) cc = new CascadeResponseContext();
                    closedNow = CascadeResponseStep.onSample(c, s, vpUsable, partner.value(), cc, cfg);
                }
            } catch (IllegalArgumentException | IllegalStateException poisoned) {
                // A deterministic exception from this loop's capture state must not become the engine's: with the
                // default restart strategy it restarted every second for an hour on the lab (2026-09-25) and starved the
                // shared TaskManager. Drop THIS loop's capture (its open event, if any, is lost - counted, logged) and go on.
                LOG.warn("response capture reset for {} after {}: {}", s.loopId, poisoned.getClass().getSimpleName(), poisoned.getMessage());
                captureReset.inc();
                capture.clear();
                return;
            }
            if (c.droppedDuplicate > dup0) droppedDuplicate.inc(c.droppedDuplicate - dup0);
            if (c.droppedLate > late0) droppedLate.inc(c.droppedLate - late0);
            if (member) {
                if (cc.signature == null) {                                     // left its cascade: back to the standalone path
                    cascadeContext.clear();
                    partner.clear();
                } else {
                    cascadeContext.update(cc);
                }
            }
            if (typed) {
                if (tc.signature == null) {                                     // left its structure: back to the standalone path
                    typeContext.clear();
                    sideHoldout.clear();
                } else {
                    typeContext.update(tc);
                }
            }
            ResponseEvaluator evaluator = closedNow.isEmpty() ? null : evaluatorFor(cfg);   // the settings hash only when a capture closed
            for (CascadeResponseStep.Stamped stamped : closedNow) {
                ResponseCapture.Closed closed = stamped.closed;
                ModelFamily family = familyFor(s);
                // CHG-212: the tuning in force at the event's step (CENTUM P / I / D over MQTT); unknown until the plant publishes it
                com.ams.flink.cplm.response.controller.CentumTuning tuning = com.ams.flink.cplm.response.controller.CentumTuning.of(closed.tuningAtT0, cfg);
                ControllerSnapshot controller = tuning == null ? ControllerSnapshot.unknown() : tuning.snapshot;
                // CHG-365: a split-range side's event is validated against, and leaves, that side's own holdout
                TypeHoldout sideModel = stamped.holdoutKey == null ? null : sideHoldout.get(stamped.holdoutKey);
                EventDataset prior = stamped.holdoutKey == null ? holdout.value() : TypeHoldout.dataset(sideModel);
                Double priorU0 = stamped.holdoutKey == null ? holdoutU0.value() : TypeHoldout.u0(sideModel);
                ResponseEvaluator.Outcome o = evaluator.evaluate(closed, family, prior, priorU0 == null ? 0 : priorU0,
                        controller, nowMs, purpose, analysisRunId, 0);
                withTuning(o.result, tuning, MAPPER);
                if (stamped.structure != null) o.result.structure = stamped.structure;
                ResponseHealthGate.onResult(o.result, closed, ht, cfg.preSupportS);   // CHG-308: reason (ENFORCE) / note (WATCH)
                if (stamped.cascade != null) {                                  // CHG-291 / CHG-292: a cascade member's event
                    o.result.cascade = stamped.cascade;
                    PairModelNote note = PairModelNote.of(o.result, stamped.structureId, stamped.role, stamped.partnerLoopId);
                    if (note != null) side.pairNote(note);
                }
                out.collect(o.result.toJson());
                for (EvidenceArtifact a : o.artifacts) {
                    for (String record : EvidenceKafkaRecords.records(a, MAPPER, o.result.emittedAtMs)) side.evidence(record);
                }
                if (o.holdoutCandidate != null && stamped.holdoutKey != null) {
                    sideHoldout.put(stamped.holdoutKey, TypeHoldout.of(o.holdoutCandidate, o.holdoutU0));
                } else if (o.holdoutCandidate != null) {
                    holdout.update(o.holdoutCandidate);
                    holdoutU0.update(o.holdoutU0);
                }
            }
            capture.update(c);
        }

        /**
         * CHG-208: the model family follows the loop's DECLARED process behaviour (a per-sample override, else an
         * EXPLICIT registry class); a loop that declares none keeps the loop-type rule (LIC integrating, else FOPDT).
         */
        static ModelFamily familyFor(CplmNormalizedSample s) {
            if (s.dynamicClassOverride != null) {
                CplmLoopDynamicsProfile.DynamicClass o = CplmLoopDynamicsProfile.DynamicClass.parse(s.dynamicClassOverride);
                if (o != CplmLoopDynamicsProfile.DynamicClass.UNKNOWN) return o.integrating() ? ModelFamily.IPDT : ModelFamily.FOPDT;
            }
            CplmLoopDynamicsProfile p = s.resolvedProfile;
            if (p != null && p.dynamicClassDeclared && p.dynamicClass != null) {
                return p.dynamicClass.integrating() ? ModelFamily.IPDT : ModelFamily.FOPDT;
            }
            String lt = s.loopType == null ? "" : s.loopType.toUpperCase();
            if (lt.startsWith("LIC")) return ModelFamily.IPDT;
            return ModelFamily.FOPDT;
        }
    }

    /** CHG-213: the event's tuning record on its result, so cplm-api keeps the loop's tuning history; nothing without a known P. */
    static void withTuning(G12Result r, com.ams.flink.cplm.response.controller.CentumTuning t, ObjectMapper m) {
        if (t == null) return;
        r.controllerSnapshotRef = t.ref;
        r.controllerSnapshot = t.body(m);
    }

    private static String argOr(String[] args, String key, String def) {
        for (int i = 0; i < args.length - 1; i++) {
            String a = args[i].startsWith("--") ? args[i].substring(2) : args[i];
            if (a.equals(key)) return args[i + 1];
        }
        return def;
    }
}
