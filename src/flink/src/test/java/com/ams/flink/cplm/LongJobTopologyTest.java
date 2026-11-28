package com.ams.flink.cplm;

import com.ams.flink.cplm.contract.CplmTopics;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.streaming.api.graph.StreamEdge;
import org.apache.flink.streaming.api.graph.StreamGraph;
import org.apache.flink.streaming.api.graph.StreamGraphHasherV2;
import org.apache.flink.streaming.api.graph.StreamNode;
import org.apache.flink.util.StringUtils;
import org.junit.Test;

import java.util.Map;
import java.util.TreeMap;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * v2.5 (2F.1 lab finding, 2026-09-16): a two-input operator's watermark is the minimum of its inputs,
 * and a control stream that carries none holds every downstream event-time timer at minus infinity -
 * the long job emitted nothing for an hour when the peer fan-out was connected after the assigner.
 *
 * <p>The first answer was to re-assign a max-based watermark right after the fan-out. Marun
 * 2026-09-27 showed what that costs on a real fleet: one watermark over sixteen interleaved partitions
 * dropped 91 % of the samples as late whenever the job trailed the feed. The invariant is now the
 * opposite: the watermark is generated per partition AT THE SOURCE, every control stream marks itself
 * idle so a join cannot hold it, and NOTHING re-derives it between the fan-out and the keyed process
 * (see {@link IngestPipelineWatermarkTest} for the pipeline side).
 *
 * <p>CHG-231: the backfill samples join the live ones in front of the profile join (final review C-I1), on their own
 * source; adding that source keeps every existing operator id, so a savepoint of the previous job restores - pinned
 * against the ids recorded from the v2.10.0 build itself.
 */
public class LongJobTopologyTest {
    private static final String BACKFILL_SOURCE_UID = "cplm-long-backfill-source";

    private static CplmJobConfig cfg(boolean backfillInput) {
        CplmJobConfig base = CplmJobConfig.fromArgs(new String[0]);
        return new CplmJobConfig(base.brokers, "AMS - CPLM Long Diagnostics Engine", base.consumerGroupId + "-long",
                base.inputTopic, base.outputTopic, base.shortFeatureTopic, base.longFeatureTopic, base.windowHours, base.outOfOrdernessMinutes,
                base.gateConfigTopic, base.gateConfigAcksTopic, base.gateConfigKey, base.site, base.backfillTopic, backfillInput);
    }

    private static StreamGraph graph(boolean backfillInput) {
        StreamExecutionEnvironment env = StreamExecutionEnvironment.createLocalEnvironment(1);
        CplmLongDiagnosticsStreamJob.build(env, cfg(backfillInput), new String[0]);
        return env.getStreamGraph();
    }

    private static StreamNode byName(StreamGraph g, String name) {
        for (StreamNode n : g.getStreamNodes()) if (name.equals(n.getOperatorName())) return n;
        return null;
    }

    private static StreamNode byUid(StreamGraph g, String uid) {
        for (StreamNode n : g.getStreamNodes()) if (uid.equals(n.getTransformationUID())) return n;
        return null;
    }

    private static boolean feeds(StreamNode from, StreamNode to) {
        for (StreamEdge e : from.getOutEdges()) if (e.getTargetId() == to.getId()) return true;
        return false;
    }

    /** operator id (the hash a savepoint maps state by) -> operator name. */
    private static Map<String, String> operatorIds(StreamGraph g) {
        Map<String, String> out = new TreeMap<>();
        for (Map.Entry<Integer, byte[]> e : new StreamGraphHasherV2().traverseStreamGraphAndGenerateHashes(g).entrySet()) {
            out.put(StringUtils.byteToHexString(e.getValue()), g.getStreamNode(e.getKey()).getOperatorName());
        }
        return out;
    }

    @Test
    public void thePeerFanoutFeedsTheKeyedProcessWithNoWatermarkReassignmentInBetween() {
        StreamExecutionEnvironment env = StreamExecutionEnvironment.createLocalEnvironment(1);
        CplmJobConfig base = CplmJobConfig.fromArgs(new String[0]);
        CplmJobConfig cfg = new CplmJobConfig(base.brokers, "AMS - CPLM Long Diagnostics Engine", base.consumerGroupId + "-long",
                base.inputTopic, base.outputTopic, base.shortFeatureTopic, base.longFeatureTopic, base.windowHours, base.outOfOrdernessMinutes);
        CplmLongDiagnosticsStreamJob.build(env, cfg, new String[0]);
        StreamGraph g = env.getStreamGraph();
        StreamNode fanout = null, keyed = null;
        for (StreamNode n : g.getStreamNodes()) {
            if ("cplm-long-peer-fanout".equals(n.getOperatorName())) fanout = n;
            if ("cplm-long-diagnostics-keyed-process".equals(n.getOperatorName())) keyed = n;
            String op = n.getOperatorFactory() == null ? "" :
                    n.getOperatorFactory().getStreamOperatorClass(getClass().getClassLoader()).getSimpleName();
            assertFalse("no max-based watermark re-assignment anywhere in the long job (2026-09-27): " + n.getOperatorName(),
                    op.contains("TimestampsAndWatermarks"));
        }
        assertNotNull("peer fan-out operator present", fanout);
        assertNotNull("keyed process present", keyed);
        boolean feedsKeyed = false;
        for (StreamEdge e : fanout.getOutEdges()) if (e.getTargetId() == keyed.getId()) feedsKeyed = true;
        assertTrue("the fan-out feeds the keyed process directly", feedsKeyed);
    }

    @Test
    public void theBackfillSamplesJoinTheLiveOnesBeforeTheProfileJoin() {
        StreamGraph g = graph(true);
        StreamNode source = byUid(g, BACKFILL_SOURCE_UID);
        assertNotNull("the backfill source, uid " + BACKFILL_SOURCE_UID, source);
        StreamNode backfill = byUid(g, "cplm-long-backfill-quality-filter");
        StreamNode live = byUid(g, "cplm-long-normalized-source-quality-filter");
        StreamNode profiles = byName(g, "cplm-sample-profile-broadcast");
        StreamNode fanout = byName(g, "cplm-long-peer-fanout");
        assertNotNull(backfill);
        // final review C-I1: a window made only of backfilled samples takes the loop's registry and bundle profile
        assertTrue("backfilled samples go through the profile join", feeds(backfill, profiles));
        assertFalse("and never around it, straight to the fan-out", feeds(backfill, fanout));
        assertTrue("the live samples still go through the profile join", feeds(live, profiles));
        assertTrue("both then reach the peer fan-out, so peers get them too", feeds(profiles, fanout));
        assertEquals("the backfill topic", CplmJobConfig.DEFAULT_BACKFILL_TOPIC, cfg(true).backfillTopic);
    }

    /**
     * Release v2.10.0's Long job, recorded from its own build (82d2d405, StreamGraphHasherV2): operator id -> operator and
     * the operators it feeds. The four control sources carry no uid, so their ids are positional; the targets tell the
     * profile join's two apart from the fan-out's two, so a swap (state restored onto the other source) fails too.
     */
    private static final String[][] RELEASE_V2100 = {
        {"038888e8df3be7a2b61d3fedbbcc500a", "cplm-sample-profile-broadcast -> [cplm-gate-config-ack-sink: Writer, cplm-long-peer-fanout]"},
        {"0b8f8bac43899f2b6b3b9594d29d8192", "cplm-capability-sink: Writer -> [cplm-capability-sink: Committer]"},
        {"15d75a8b8d3fcac3af33c2921707b830", "cplm-long-diagnostics-sink: Committer -> []"},
        {"17eb610932025459281ab661c6092dc1", "cplm-gate-config-ack-sink: Writer -> [cplm-gate-config-ack-sink: Committer]"},
        {"3ba1d27b7fde4848a86e865c6c402dfa", "Source: cplm-profile-broadcast-legacy-source -> [cplm-long-peer-fanout]"},
        {"440d3fe5ffb6015f3d75011438ba0089", "cplm-long-diagnostics-keyed-process -> [cplm-long-diagnostics-serialize, cplm-long-evidence-sink: Writer]"},
        {"49cecb5e4a4960c4968859b10703fa05", "cplm-long-peer-fanout -> [cplm-long-diagnostics-keyed-process]"},
        {"50d843c33f8c51859d34509d35d72c81", "cplm-gate-config-ack-sink: Committer -> []"},
        {"581dd285790e5b965097d9bd20ce817d", "Source: cplm-long-normalized-source -> [cplm-long-normalized-source-parse]"},
        {"605b35e407e90cda15ad084365733fdd", "Source: cplm-gate-config-broadcast-source -> [cplm-sample-profile-broadcast]"},
        {"796e81622dffa7b6a0e8ab68c944ddda", "cplm-capability-sink: Committer -> []"},
        {"86da5e82a57dd9281f990dbb45b6f4f8", "cplm-long-normalized-source-quality-filter -> [cplm-sample-profile-broadcast]"},
        {"ad5fb594f90e741cc66476bbb5e8d6b4", "cplm-long-diagnostics-sink: Writer -> [cplm-long-diagnostics-sink: Committer]"},
        {"aff60e219d047ac51f4ad47103884318", "cplm-long-evidence-sink: Committer -> []"},
        {"b6f157103e0e8095a6d5c6839de302bd", "Source: cplm-capability-announce -> [cplm-capability-sink: Writer]"},
        {"c6363fee0afe77a81035098a5e9e5255", "cplm-long-evidence-sink: Writer -> [cplm-long-evidence-sink: Committer]"},
        {"cc00d8d0e504d2a24c81b001af739dec", "cplm-long-diagnostics-serialize -> [cplm-long-diagnostics-sink: Writer]"},
        {"d7a757e8c012cb0a2a1638221f5a888d", "cplm-long-normalized-source-parse -> [cplm-long-normalized-source-quality-filter]"},
        {"f05783c945e9c31c8a9c42083615d38b", "Source: cplm-gate-config-broadcast-source -> [cplm-long-peer-fanout]"},
        {"feca28aff5a3958840bee985ee7de4d3", "Source: cplm-profile-broadcast-legacy-source -> [cplm-sample-profile-broadcast]"},
    };

    /** operator id -> "name -> [the operators it feeds]". */
    private static Map<String, String> described(StreamGraph g) {
        Map<String, String> out = new TreeMap<>();
        for (Map.Entry<Integer, byte[]> e : new StreamGraphHasherV2().traverseStreamGraphAndGenerateHashes(g).entrySet()) {
            java.util.TreeSet<String> targets = new java.util.TreeSet<>();
            for (StreamEdge edge : g.getStreamNode(e.getKey()).getOutEdges()) targets.add(g.getStreamNode(edge.getTargetId()).getOperatorName());
            out.put(StringUtils.byteToHexString(e.getValue()), g.getStreamNode(e.getKey()).getOperatorName() + " -> " + targets);
        }
        return out;
    }

    @Test
    public void everyReleaseV2100OperatorIdIsKeptOnTheSameOperator() {
        for (boolean backfillInput : new boolean[]{false, true}) {
            Map<String, String> now = described(graph(backfillInput));
            for (String[] op : RELEASE_V2100) {
                assertEquals("v2.10.0 operator id " + op[0] + " (backfill input " + backfillInput + "); a savepoint maps state by it",
                        op[1], now.get(op[0]));
            }
            assertEquals(backfillInput ? RELEASE_V2100.length + 3 : RELEASE_V2100.length, now.size());
        }
    }

    /** Final review C (M4): --backfill-topic is never a topic the live stack uses, nor another backfill path's. */
    @Test
    public void theBackfillTopicIsNeverALiveTopic() {
        CplmJobConfig base = cfg(true);
        String[] refused = {CplmTopics.LOOP_SAMPLES, CplmTopics.LONG_FEATURES, CplmTopics.SHORT_FEATURES, CplmTopics.GATE_CONFIG,
                CplmTopics.GATE_CONFIG_ACKS, CplmTopics.CONDITION_EVENTS, CplmTopics.RESPONSE_RESULTS, CplmTopics.GATE_RESULTS,
                CplmTopics.GATE_EVIDENCE, CplmTopics.METADATA_UPDATES, CplmTopics.CONDITION_BACKFILL, CplmTopics.BACKFILL_RUNS,
                "plant.samples.v9"};                                       // the job's own --input-topic, whatever its name
        for (String topic : refused) {
            CplmJobConfig c = new CplmJobConfig(base.brokers, base.jobName, base.consumerGroupId, "plant.samples.v9", base.outputTopic,
                    base.shortFeatureTopic, base.longFeatureTopic, base.windowHours, base.outOfOrdernessMinutes, base.gateConfigTopic,
                    base.gateConfigAcksTopic, base.gateConfigKey, base.site, topic, true);
            try {
                CplmLongDiagnosticsStreamJob.build(StreamExecutionEnvironment.createLocalEnvironment(1), c, new String[0]);
                fail("--backfill-topic " + topic + " must be refused");
            } catch (IllegalArgumentException expected) {
                assertTrue(expected.getMessage(), expected.getMessage().contains("--backfill-topic " + topic));
            }
        }
        CplmLongDiagnosticsStreamJob.build(StreamExecutionEnvironment.createLocalEnvironment(1), cfg(true), new String[0]);   // the default
    }

    /** Final review C (M4): --long-backfill-input is read strictly; a mistyped value no longer means "on". */
    @Test
    public void theBackfillSwitchIsReadStrictly() {
        assertTrue(CplmJobConfig.fromArgs(new String[0]).longBackfillInput);
        assertFalse(CplmJobConfig.fromArgs(new String[]{"--long-backfill-input", " FALSE "}).longBackfillInput);
        assertTrue(CplmJobConfig.fromArgs(new String[]{"--long-backfill-input", "true"}).longBackfillInput);
        try {
            CplmJobConfig.fromArgs(new String[]{"--long-backfill-input", "flase"});
            fail("a mistyped switch must fail the submit");
        } catch (IllegalArgumentException expected) {
            assertTrue(expected.getMessage(), expected.getMessage().contains("--long-backfill-input"));
        }
    }

    @Test
    public void theBackfillInputCanBeSwitchedOff() {
        assertNull("--long-backfill-input false: no backfill source", byUid(graph(false), BACKFILL_SOURCE_UID));
    }

    @Test
    public void theBackfillInputNeedsAPositiveAutoWatermarkInterval() {
        StreamExecutionEnvironment env = StreamExecutionEnvironment.createLocalEnvironment(1);
        env.getConfig().setAutoWatermarkInterval(0);
        try {
            CplmLongDiagnosticsStreamJob.build(env, cfg(true), new String[0]);
            fail("the always-idle backfill input marks itself idle only on a periodic emit");
        } catch (IllegalStateException expected) {
            assertTrue(expected.getMessage(), expected.getMessage().contains("auto-watermark"));
        }
        StreamExecutionEnvironment off = StreamExecutionEnvironment.createLocalEnvironment(1);
        off.getConfig().setAutoWatermarkInterval(0);
        CplmLongDiagnosticsStreamJob.build(off, cfg(false), new String[0]);     // nothing to mark idle: builds
    }

    @Test
    public void addingTheBackfillInputKeepsEveryExistingOperatorId() {
        Map<String, String> before = operatorIds(graph(false));                // the job as it was before CHG-231
        Map<String, String> after = operatorIds(graph(true));
        // an id a uid-less operator had is positional: a shift either loses it or hands it (and its state) to a neighbour
        Map<String, String> moved = new TreeMap<>();
        for (Map.Entry<String, String> e : before.entrySet()) {
            if (!e.getValue().equals(after.get(e.getKey()))) moved.put(e.getKey(), e.getValue());
        }
        assertTrue("operator ids a savepoint of the previous job would no longer find, or find on another operator: "
                + moved.values(), moved.isEmpty());
        assertTrue("the backfill input adds operators", after.size() > before.size());
    }
}
