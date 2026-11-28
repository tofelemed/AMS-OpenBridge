package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.contract.CplmTopics;
import com.ams.flink.cplm.response.ResponseJobConfig;
import org.apache.flink.api.connector.sink2.Sink;
import org.apache.flink.api.connector.sink2.SinkWriter;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.datastream.SingleOutputStreamOperator;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.junit.Before;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * CHG-235 (ruling 28 Nov): the recalculated System Response events and condition events never go on the live topics -
 * the live Flink jobs, Fusion among them, read those. They go on their own backfill topics (job arguments, defaults
 * {@code traverse.cpa.clpm.response.results.backfill.v1} / {@code traverse.cpa.clpm.condition.backfill.v1}), keyed by
 * loop_id; the evidence topic is a job argument too. The sinks are attached exactly as {@code main} attaches them, with a
 * recording sink in place of Kafka.
 */
public class RecalcSinksTest {
    private static final String RUN_A = CplmBackfillRecalcJobTest.RUN_A;
    private static final String RESPONSE_BACKFILL = "traverse.cpa.clpm.response.results.backfill.v1";
    private static final String CONDITION_BACKFILL = "traverse.cpa.clpm.condition.backfill.v1";

    @Before
    public void reset() {
        FakeHistorian.reset();
        TopicSink.ATTACHED.clear();
        TopicSink.RECORDS.clear();
    }

    @Test
    public void nothing_emitted_to_the_live_topics() throws Exception {
        ResponseDay.registerHistorian(true);
        ConditionDay.registerHistorian();
        RecalcPlan p = plan(Arrays.asList(ResponseDay.FIC6, ConditionDay.LIC8));
        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        SingleOutputStreamOperator<String> recalculated = CplmBackfillRecalcJob.build(env, p, Collections.emptyList(), new FakeHistorian(true));
        CplmBackfillRecalcJob.attachSinks(recalculated, p, TopicSink::new);
        env.execute("sinks");

        assertEquals("the run's sinks: topic and record key", Arrays.asList(CplmTopics.GATE_RESULTS + "|loop_id",
                CplmTopics.GATE_EVIDENCE + "|method_run_id", RESPONSE_BACKFILL + "|loop_id", CONDITION_BACKFILL + "|loop_id"), TopicSink.ATTACHED);
        for (String live : Arrays.asList(CplmTopics.RESPONSE_RESULTS, CplmTopics.CONDITION_EVENTS)) {
            assertFalse(live + " is never written", TopicSink.RECORDS.containsKey(live));
            for (String attached : TopicSink.ATTACHED) assertFalse(attached.startsWith(live + "|"));
        }
        List<ObjectNode> responses = RecalcJobRun.parsed(records(RESPONSE_BACKFILL));
        List<ObjectNode> conditions = RecalcJobRun.parsed(records(CONDITION_BACKFILL));
        assertFalse("System Response events were recalculated", responses.isEmpty());
        assertFalse("condition events were recalculated", conditions.isEmpty());
        for (ObjectNode n : responses) {
            assertEquals("BACKFILL", n.path("purpose").asText());
            assertEquals(RUN_A, n.path("analysis_run_id").asText());
            assertFalse("the record key", n.path("loop_id").asText().isEmpty());
            assertFalse(n.path("event_id").asText().isEmpty());
        }
        for (ObjectNode n : conditions) {
            assertEquals("BACKFILL", n.path("purpose").asText());
            assertEquals(RUN_A, n.path("analysis_run_id").asText());
            assertEquals("CLOSED", n.path("state").asText());
            assertFalse("the record key", n.path("loop_id").asText().isEmpty());
        }
        for (ObjectNode n : RecalcJobRun.parsed(records(CplmTopics.GATE_RESULTS))) assertEquals("BACKFILL", n.path("purpose").asText());
        assertEquals("the plant clock is not given: no evidence", Collections.emptyList(), records(CplmTopics.GATE_EVIDENCE));
    }

    @Test
    public void topics_are_job_arguments_never_the_live_ones() throws Exception {
        RecalcPlan defaults = plan(Collections.singletonList(ConditionDay.LIC8));
        assertEquals(RESPONSE_BACKFILL, defaults.responseBackfillTopic);
        assertEquals(CONDITION_BACKFILL, defaults.conditionBackfillTopic);
        assertEquals(RESPONSE_BACKFILL, CplmTopics.RESPONSE_RESULTS_BACKFILL);
        assertEquals(CONDITION_BACKFILL, CplmTopics.CONDITION_BACKFILL);
        assertEquals("the live default", CplmTopics.GATE_EVIDENCE, defaults.evidenceTopic);

        RecalcPlan named = plan(Collections.singletonList(ConditionDay.LIC8), "--response-backfill-topic", "r.v1",
                "--condition-backfill-topic", "c.v1", "--evidence-topic", "e.v1");
        assertEquals("r.v1", named.responseBackfillTopic);
        assertEquals("c.v1", named.conditionBackfillTopic);
        assertEquals("e.v1", named.evidenceTopic);
        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        CplmBackfillRecalcJob.attachSinks(CplmBackfillRecalcJob.build(env, named, Collections.emptyList(), new FakeHistorian(true)), named, TopicSink::new);
        assertEquals(Arrays.asList(CplmTopics.GATE_RESULTS + "|loop_id", "e.v1|method_run_id", "r.v1|loop_id", "c.v1|loop_id"), TopicSink.ATTACHED);

        // final review C: ANY topic the live stack uses is refused, and another backfill path's topic too
        String[] liveTopics = {CplmTopics.LOOP_SAMPLES, CplmTopics.SHORT_FEATURES, CplmTopics.LONG_FEATURES, CplmTopics.GATE_CONFIG,
                CplmTopics.GATE_CONFIG_ACKS, CplmTopics.METADATA_UPDATES, CplmTopics.PARAMETER_SET, CplmTopics.RESPONSE_RESULTS,
                CplmTopics.CONDITION_EVENTS, CplmTopics.GATE_RESULTS, CplmTopics.LOOP_SAMPLES_BACKFILL, CplmTopics.BACKFILL_RUNS};
        refused("--response-backfill-topic", liveTopics, CplmTopics.GATE_EVIDENCE, CplmTopics.CONDITION_BACKFILL);
        refused("--condition-backfill-topic", liveTopics, CplmTopics.GATE_EVIDENCE, CplmTopics.RESPONSE_RESULTS_BACKFILL);
        // the evidence goes to the live evidence topic (no live Flink job reads it), never to another live topic
        refused("--evidence-topic", liveTopics, CplmTopics.CONDITION_BACKFILL, CplmTopics.RESPONSE_RESULTS_BACKFILL);
        assertEquals(CplmTopics.GATE_EVIDENCE, plan(Collections.singletonList(ConditionDay.LIC8), "--evidence-topic", CplmTopics.GATE_EVIDENCE).evidenceTopic);
    }

    private static void refused(String arg, String[] topics, String... more) {
        List<String> all = new ArrayList<>(Arrays.asList(topics));
        all.addAll(Arrays.asList(more));
        for (String topic : all) {
            try {
                plan(Collections.singletonList(ConditionDay.LIC8), arg, topic);
                fail(arg + " " + topic + ": a live topic (or another backfill path's) must be refused");
            } catch (IllegalArgumentException e) {
                assertTrue(e.getMessage(), e.getMessage().contains(arg + " " + topic));
            }
        }
    }

    @Test
    public void response_settings_are_the_live_jobs_arguments() {
        assertEquals("no --g12-*: the live Response job's defaults (the plant passes none)",
                ResponseJobConfig.fromArgs(new String[0]).bundleHash(), plan(Collections.singletonList(ConditionDay.LIC8)).responseConfig.bundleHash());
        ResponseJobConfig c = plan(Collections.singletonList(ConditionDay.LIC8), "--g12-tail-dwell-s", "150",
                "--response-capture-modes", "AUT,CAS").responseConfig;
        assertEquals(150, c.tailDwellS, 0);
        assertTrue(c.capturesIn("CAS"));

        // ruling on concern 1: the response replay's own warm-up before read-from - by default the live job's longest capture
        RecalcPlan defaults = plan(Collections.singletonList(ConditionDay.LIC8));
        assertEquals(4 * 3_600_000L, defaults.responseWarmupMs);
        assertEquals(READ_FROM - 4 * 3_600_000L, defaults.responseReadFromMs());
        assertEquals("it follows the live capture limit", 7_200_000L,
                plan(Collections.singletonList(ConditionDay.LIC8), "--g12-max-capture-s", "7200").responseWarmupMs);
        assertEquals(60_000L, plan(Collections.singletonList(ConditionDay.LIC8), "--response-warmup-ms", "60000").responseWarmupMs);
        try {
            plan(Collections.singletonList(ConditionDay.LIC8), "--response-warmup-ms", "-1");
            fail("a negative warm-up must be refused");
        } catch (IllegalArgumentException e) {
            assertTrue(e.getMessage(), e.getMessage().contains("--response-warmup-ms"));
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────────────────────────

    /** One segment of {@code loops}, no bundle, first mark = last mark (events from 00:45 to 24:45). */
    private static RecalcPlan plan(List<String> loops, String... extra) {
        String[] base = GoldenDay.args(RUN_A, loops, (ObjectNode) null, READ_FROM, FIRST_MARK, FIRST_MARK, null);
        String[] args = Arrays.copyOf(base, base.length + extra.length);
        System.arraycopy(extra, 0, args, base.length, extra.length);
        return RecalcPlan.fromArgs(ParameterTool.fromArgs(args), Collections.emptyMap());
    }

    private static List<String> records(String topic) {
        List<String> r = TopicSink.RECORDS.get(topic);
        return r == null ? Collections.emptyList() : new ArrayList<>(r);
    }

    /** A sink standing in for Kafka: it records how it was attached (topic|key) and what reached it, per topic. */
    static final class TopicSink implements Sink<String> {
        private static final long serialVersionUID = 1L;
        static final List<String> ATTACHED = Collections.synchronizedList(new ArrayList<>());
        static final Map<String, List<String>> RECORDS = new ConcurrentHashMap<>();
        private final String topic;

        TopicSink(String topic, String keyField) {
            this.topic = topic;
            ATTACHED.add(topic + "|" + keyField);
        }

        @Override
        public SinkWriter<String> createWriter(InitContext context) {
            String t = topic;
            return new SinkWriter<String>() {
                @Override
                public void write(String element, Context ctx) {
                    RECORDS.computeIfAbsent(t, k -> Collections.synchronizedList(new ArrayList<>())).add(element);
                }

                @Override
                public void flush(boolean endOfInput) {
                }

                @Override
                public void close() {
                }
            };
        }
    }
}
