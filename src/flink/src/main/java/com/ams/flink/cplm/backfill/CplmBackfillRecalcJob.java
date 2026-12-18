package com.ams.flink.cplm.backfill;

import com.ams.flink.KafkaSinks;
import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmParameterUpdateReader;
import com.ams.flink.cplm.contract.CplmTopics;
import com.ams.flink.cplm.evidence.EvidenceKafkaRecords;
import com.ams.flink.cplm.ondemand.EvaluationSources;
import org.apache.flink.api.common.RuntimeExecutionMode;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.api.connector.sink2.Sink;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.datastream.SingleOutputStreamOperator;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;

import java.util.List;
import java.util.Map;
import java.util.function.BiFunction;

/**
 * CHG-232 (data-gap backfill, Task 3.2): the bounded recalculation job. After a backfill has loaded a gap into the
 * historian, cplm-api (Task 3.4) submits this job per configuration segment; it recalculates the Long-diagnostics and
 * Fusion results of past 15-minute marks from the historian with the live jobs' own code ({@link RecalcWalk}:
 * LongMarkCalculator + FusionStep) and writes the target verdicts to the gate-results topic with purpose BACKFILL,
 * calculation_source flink and the run's analysis_run_id, keyed by loop_id. cplm-api stores them as the official
 * results (Task 3.3).
 *
 * <p>BATCH runtime mode: the loops of the run are a bounded collection, spread over {@code --parallelism} subtasks; each
 * subtask reads one loop (and its peers) at a time from IoTDB. The registry (profiles, peer links, evidence flags) is
 * read once by the driver from the same compacted topics the live control broadcast reads. The sink is
 * AT_LEAST_ONCE without transactions: cplm-api takes the topic's end offsets when the job is FINISHED, and a redelivered
 * row is skipped by its analysis_run_id.
 *
 * <p>CHG-232 (Task 3.2b): at each target mark that is a plant boundary for its kind, the window's boundary evidence set
 * as the live Long and Fusion jobs emit it ({@link RecalcEvidence}: their own builder and stamp, plus provenance purpose
 * BACKFILL and the run's analysis_run_id) goes to the evidence topic, keyed by method_run_id like the live evidence
 * sinks, AT_LEAST_ONCE like the gate rows (cplm-api's evidence store is idempotent per evidence id and chunk). The plant
 * clock comes from the live jobs' arguments ({@link RecalcPlan#evidencePolicy}); without it no evidence is emitted.
 *
 * <p>CHG-235 (Tasks 4.2 / 4.3 Part A): the events of the recalculated range [first mark - 24 h, last mark] - the
 * condition events of the walk's own detector replay ({@link RecalcConditions}: CLOSED, ending in the range) and the
 * System Response events of the live Response job's step replayed over the loop's samples ({@link RecalcResponse}: closed,
 * the step in the range) - each the unchanged live record plus purpose BACKFILL and the run's analysis_run_id, go to
 * their own backfill topics (ruling 28 Nov: never the live ones, which live Flink jobs read; cplm-api alone reads these),
 * keyed by loop_id, AT_LEAST_ONCE (cplm-api stores them idempotently by event id / condition identity).
 *
 * <p>Never submitted at stack start (scripts/ensure_flink_jobs.py, infra/docker/flink-submit-cplm.sh): one run per
 * backfill segment, named after its analysis run.
 */
public final class CplmBackfillRecalcJob {
    public static final String PURPOSE = "BACKFILL";
    public static final String CALCULATION_SOURCE = "flink";
    /** Final review C-I3: the top-level key of a recalculated row whose window held historian rows without a stored quality. */
    public static final String QUALITY_ASSUMED_KEY = "historian_quality_assumed";
    private static final ObjectMapper MAPPER = new ObjectMapper();

    private CplmBackfillRecalcJob() {
    }

    public static void main(String[] args) throws Exception {
        RecalcPlan plan = RecalcPlan.fromArgs(ParameterTool.fromArgs(args), System.getenv());
        // the registry as the live control broadcast holds it: profile attributes, peer lists, step-test / peer evidence
        List<String> updates = CplmParameterUpdateReader.readParameterUpdates(plan.brokers);
        // CHG-306 (H2.5): the device intervals, so a recalculated window is judged with health exactly when the live one was
        List<String> healthRecords = CplmParameterUpdateReader.readDeviceIntervals(plan.brokers);
        System.out.println("CPLM_BACKFILL_HEALTH run=" + plan.analysisRunId + " device_intervals=" + healthRecords.size());
        System.out.println("CPLM_BACKFILL_RECALC_START run=" + plan.analysisRunId + " loops=" + plan.loops.size()
                + " read_from=" + plan.readFromMs + " first_mark=" + plan.firstMarkMs + " last_mark=" + plan.lastMarkMs
                + " bundle=" + (plan.bundle == null ? "none" : plan.bundle.hash) + " registry_records=" + updates.size()
                + " row_limit=" + plan.rowLimit()
                + " series_cache=" + plan.seriesCache);
        if (plan.evidenceOffReason != null) {
            System.out.println("CPLM_BACKFILL_EVIDENCE_OFF run=" + plan.analysisRunId + " reason=" + plan.evidenceOffReason);
        } else {
            System.out.println("CPLM_BACKFILL_EVIDENCE run=" + plan.analysisRunId + " plant_tz=" + plan.evidencePolicy.plantClock.spec
                    + " day_start=" + plan.evidencePolicy.plantClock.dayStart() + " boundary_kinds=" + plan.evidencePolicy.boundaryKinds
                    + " max_cycles=" + plan.evidencePolicy.maxCycles);
        }
        if (!plan.ignoredTargetKinds().isEmpty()) {
            // fix round 1: a target of a kind the fusion job never fuses (4h) cannot be written - said, not failed
            System.out.println("CPLM_BACKFILL_TARGETS_IGNORED run=" + plan.analysisRunId + " kinds=" + plan.ignoredTargetKinds()
                    + " fused_kinds=" + plan.fuseKinds);
        }

        System.out.println("CPLM_BACKFILL_EVENTS run=" + plan.analysisRunId + " response_topic=" + plan.responseBackfillTopic
                + " condition_topic=" + plan.conditionBackfillTopic + " evidence_topic=" + plan.evidenceTopic
                + " events_from=" + plan.eventsFromMs() + " warmup_s=" + (plan.eventsFromMs() - plan.readFromMs) / 1000
                + " response_read_from=" + plan.responseReadFromMs() + " response_warmup_s=" + plan.responseWarmupMs / 1000
                + " response_settings=" + plan.responseConfig.bundleHash());
        // CHG-239 (3.7): with the run's gap only the System Response events whose step lies in W are sent and fitted
        System.out.println("CPLM_BACKFILL_RESPONSE_WINDOW run=" + plan.analysisRunId
                + (plan.gapGiven ? " gap_from=" + plan.gapFromMs + " gap_to=" + plan.gapToMs : " gap=none")
                + " events_from=" + plan.responseEventsFromMs() + " events_to=" + plan.responseEventsToMs()
                + (plan.responseEventsFromMs() > plan.responseEventsToMs() ? " empty=true" : ""));

        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        SingleOutputStreamOperator<String> recalculated = build(env, plan, updates,
                new EvaluationSources.IotDbHistorian(plan.iotdbHost, plan.iotdbPort, plan.iotdbUser, plan.iotdbPassword), healthRecords);
        attachSinks(recalculated, plan, (topic, keyField) -> KafkaSinks.keyedByJsonField(plan.brokers, topic, keyField));
        env.execute(jobName(plan));
    }

    /**
     * Every sink of the run, as {@code main} attaches them ({@code sinkFor}: topic, record key field -> the sink; main
     * builds keyed AT_LEAST_ONCE Kafka sinks). CHG-235 (ruling 28 Nov): the System Response and condition events go to
     * their backfill topics, never to the live ones (RecalcPlan refuses those), keyed by loop_id.
     */
    public static void attachSinks(SingleOutputStreamOperator<String> recalculated, RecalcPlan plan,
                                   BiFunction<String, String, Sink<String>> sinkFor) {
        recalculated.sinkTo(sinkFor.apply(CplmTopics.GATE_RESULTS, "loop_id"))
                .name("cplm-backfill-gate-sink")
                .uid("cplm-backfill-gate-sink");
        // CHG-232 (3.2b): keyed and delivered as the live evidence sinks (method_run_id, AT_LEAST_ONCE)
        evidence(recalculated).sinkTo(sinkFor.apply(plan.evidenceTopic, EvidenceKafkaRecords.KEY_FIELD))
                .name("cplm-backfill-evidence-sink")
                .uid("cplm-backfill-evidence-sink");
        responses(recalculated).sinkTo(sinkFor.apply(plan.responseBackfillTopic, "loop_id"))
                .name("cplm-backfill-response-sink")
                .uid("cplm-backfill-response-sink");
        conditions(recalculated).sinkTo(sinkFor.apply(plan.conditionBackfillTopic, "loop_id"))
                .name("cplm-backfill-condition-sink")
                .uid("cplm-backfill-condition-sink");
    }

    /** The job graph up to the sinks (a test collects it): BATCH, the run's loops spread over the subtasks; the gate rows. */
    public static SingleOutputStreamOperator<String> build(StreamExecutionEnvironment env, RecalcPlan plan, List<String> parameterUpdates,
                                                           EvaluationSources.Historian historian) {
        return build(env, plan, parameterUpdates, historian, null);
    }

    /** CHG-306: with the health context topic's device intervals (null = none: health as before H2). */
    public static SingleOutputStreamOperator<String> build(StreamExecutionEnvironment env, RecalcPlan plan, List<String> parameterUpdates,
                                                           EvaluationSources.Historian historian, List<String> healthRecords) {
        return loops(env, plan, parameterUpdates)
                .process(new RecalcLoopFn(plan, parameterUpdates, historian).withHealthRecords(healthRecords))
                .returns(Types.STRING)
                .name("cplm-backfill-recalculate")
                .uid("cplm-backfill-recalculate")
                // CHG-239 (3.7 test run): set on the operator itself - in BATCH, Flink 1.18's adaptive batch scheduler derives the
                // parallelism of an operator without one from its input volume (a short list of loop ids: 1), so env.setParallelism
                // alone left the whole run on one subtask whatever --parallelism said
                .setParallelism(plan.parallelism);
    }

    /**
     * The run's loops routed to the subtasks (BATCH, --parallelism). CHG-239 (3.6): with a series cache, linked loops share a
     * subtask, back to back, so a peer's series is read once; 3.6 review (Important 1): the components are numbered largest
     * first and dealt out by number modulo the subtasks, from one source emitting them in that order - even and deterministic
     * (keyBy's hash spread a few loops at random). --series-cache 0 keeps the plain rebalance of before.
     */
    static DataStream<String> loops(StreamExecutionEnvironment env, RecalcPlan plan, List<String> parameterUpdates) {
        env.setRuntimeMode(RuntimeExecutionMode.BATCH);
        env.setParallelism(plan.parallelism);
        if (plan.seriesCache <= 0) {
            return env.fromCollection(plan.loopIds(), Types.STRING)
                    .name("cplm-backfill-loops")
                    .uid("cplm-backfill-loops")
                    .rebalance();
        }
        Map<String, String> componentOf = RecalcGrouping.components(plan, CplmParameterUpdateReader.lookupFrom(parameterUpdates));
        return env.fromCollection(RecalcGrouping.ordered(componentOf), Types.STRING)
                .name("cplm-backfill-loops")
                .uid("cplm-backfill-loops")
                .setParallelism(1)                                  // one emitter: each subtask receives its components in order
                .partitionCustom(new RecalcGrouping.Deal(), new RecalcGrouping.ComponentNumber(RecalcGrouping.numbers(componentOf)));
    }

    /** CHG-232 (3.2b): the boundary evidence records of a built graph ({@link RecalcLoopFn#EVIDENCE}). */
    public static DataStream<String> evidence(SingleOutputStreamOperator<String> recalculated) {
        return recalculated.getSideOutput(RecalcLoopFn.EVIDENCE);
    }

    /** CHG-235 (Task 4.2 Part A): the recalculated System Response events of a built graph ({@link RecalcLoopFn#RESPONSES}). */
    public static DataStream<String> responses(SingleOutputStreamOperator<String> recalculated) {
        return recalculated.getSideOutput(RecalcLoopFn.RESPONSES);
    }

    /** CHG-235 (Task 4.3 Part A): the recalculated condition events of a built graph ({@link RecalcLoopFn#CONDITIONS}). */
    public static DataStream<String> conditions(SingleOutputStreamOperator<String> recalculated) {
        return recalculated.getSideOutput(RecalcLoopFn.CONDITIONS);
    }

    public static String jobName(RecalcPlan plan) {
        return "AMS - CPLM Backfill Recalculation [" + plan.analysisRunId + "]";
    }

    /** The gate-results record of a recalculated verdict: the live JSON with purpose BACKFILL, the run id and calculation_source flink. */
    public static String backfillJson(CplmGateResult result, String analysisRunId) throws Exception {
        return backfillJson(result, analysisRunId, false);
    }

    /**
     * The same record; final review C-I3 (contract ruling (b)): when the window holds a sample whose quality the historian
     * did not store (a row written before the quality measurement existed, read as GOOD by assumption), the top-level key
     * {@value #QUALITY_ASSUMED_KEY} = true - cplm-api then only inserts the row where none exists, never replaces one.
     * Absent otherwise.
     */
    public static String backfillJson(CplmGateResult result, String analysisRunId, boolean historianQualityAssumed) throws Exception {
        result.purpose = PURPOSE;
        result.analysisRunId = analysisRunId;
        ObjectNode root = (ObjectNode) MAPPER.readTree(result.toJson());
        root.put("calculation_source", CALCULATION_SOURCE);
        if (historianQualityAssumed) root.put(QUALITY_ASSUMED_KEY, true);
        return MAPPER.writeValueAsString(root);
    }
}
