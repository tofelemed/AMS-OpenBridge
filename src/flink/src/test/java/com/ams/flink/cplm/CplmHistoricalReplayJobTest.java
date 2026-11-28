package com.ams.flink.cplm;

import com.ams.flink.cplm.replay.IotDbBoundedSource;
import org.apache.flink.api.common.RuntimeExecutionMode;
import org.apache.flink.streaming.api.datastream.DataStreamSource;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.streaming.api.functions.sink.DiscardingSink;
import org.apache.flink.streaming.api.graph.StreamGraph;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertTrue;

/**
 * 2026-10-03 (Marun, CHG-036): every historian-backed bounded run (REPLAY with source=iotdb, and every
 * EVIDENCE_RECONSTRUCTION since the workbench moved to the historian) was refused by the JobManager at
 * submit time: "Detected an UNBOUNDED source with the 'execution.runtime-mode' set to 'BATCH'". A legacy
 * {@code env.addSource(SourceFunction)} is CONTINUOUS_UNBOUNDED by declaration whatever its run() does;
 * the job runs in BATCH like its Kafka branch (bounded offsets). The historian source must be declared
 * BOUNDED. The graph check below is what the JobManager runs before scheduling - no cluster, no IoTDB.
 */
public class CplmHistoricalReplayJobTest {

    private static IotDbBoundedSource source() {
        return new IotDbBoundedSource("iotdb", 6667, "root", "root", "site1", "FIC10302", null, 0L, 1_000L);
    }

    @Test
    public void historianSourceIsBoundedSoBatchModeAcceptsIt() {
        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        env.setRuntimeMode(RuntimeExecutionMode.BATCH);
        DataStreamSource<CplmNormalizedSample> samples = CplmHistoricalReplayJob.historianSource(env, source());
        samples.addSink(new DiscardingSink<>());
        StreamGraph graph = env.getStreamGraph();          // the JobManager's pre-flight; threw for the legacy wiring
        assertEquals(1, graph.getSourceIDs().size());
        assertEquals(1, samples.getParallelism());
        assertTrue(graph.getStreamNode(graph.getSourceIDs().iterator().next()).getOperatorName().contains("iotdb"));
    }

    /**
     * Marun 2026-10-03 (CHG-036, third cause): the compose files hand the Flink containers the historian password as
     * IOTDB_PASS (what every other job reads), the replay job read IOTDB_PASSWORD and fell back to root -
     * "801: Authentication failed" on the first historian-backed run at a plant with a real password.
     */
    @Test
    public void historianCredentialsFollowTheFleetEnvNames() {
        java.util.Map<String, String> fleet = java.util.Map.of("IOTDB_PASS", "plant-secret", "IOTDB_USER", "ams");
        assertEquals("plant-secret", CplmHistoricalReplayJob.envFirst(fleet, "root", "IOTDB_PASS", "IOTDB_PASSWORD"));
        assertEquals("ams", CplmHistoricalReplayJob.envFirst(fleet, "root", "IOTDB_USER"));
        java.util.Map<String, String> legacy = java.util.Map.of("IOTDB_PASSWORD", "old-name");
        assertEquals("old-name", CplmHistoricalReplayJob.envFirst(legacy, "root", "IOTDB_PASS", "IOTDB_PASSWORD"));
        assertEquals("root", CplmHistoricalReplayJob.envFirst(java.util.Map.of("IOTDB_PASS", ""), "root", "IOTDB_PASS", "IOTDB_PASSWORD"));
    }

    /**
     * Marun 2026-10-03 (CHG-036, fourth cause): the historian writer stores loops under its configured root
     * prefix (IotDbWriteOptions.LoopRootPrefix, default root.site1.cpm) with SafeNode names (leading digit
     * prefixed by '_'); the replay job built root.<registry site>.cpm.<loop> from --site (hdpe at Marun) and
     * read nothing. The device comes from --iotdb-device (cplm-api), else --iotdb-root-prefix, else the
     * LOOP_ROOT_PREFIX env, else root.site1.cpm - never from the registry site.
     */
    @Test
    public void historianDeviceFollowsTheWriterNotTheRegistrySite() {
        java.util.Map<String, String> noEnv = java.util.Map.of();
        assertEquals("root.site1.cpm.PIC30611",
                CplmHistoricalReplayJob.historianDevice(args("--site", "hdpe", "--loop-id", "PIC30611"), noEnv, "PIC30611"));
        assertEquals("root.plant.cpm.PIC30611",
                CplmHistoricalReplayJob.historianDevice(args("--iotdb-root-prefix", "root.plant.cpm"), noEnv, "PIC30611"));
        assertEquals("root.x.cpm.Y",
                CplmHistoricalReplayJob.historianDevice(args("--iotdb-device", "root.x.cpm.Y", "--iotdb-root-prefix", "root.plant.cpm"), noEnv, "PIC30611"));
        assertEquals("root.env.cpm.PIC30611",
                CplmHistoricalReplayJob.historianDevice(args(), java.util.Map.of("LOOP_ROOT_PREFIX", "root.env.cpm"), "PIC30611"));
        assertEquals("root.site1.cpm.FIC_10409", CplmHistoricalReplayJob.historianDevice(args(), noEnv, "FIC-10409"));
        assertEquals("root.site1.cpm._101FIC", CplmHistoricalReplayJob.historianDevice(args(), noEnv, "101FIC"));   // SafeNode's digit rule
    }

    private static org.apache.flink.api.java.utils.ParameterTool args(String... a) {
        return org.apache.flink.api.java.utils.ParameterTool.fromArgs(a);
    }

    @Test
    public void legacyAddSourceIsWhatBatchModeRefuses() {
        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        env.setRuntimeMode(RuntimeExecutionMode.BATCH);
        env.addSource(source()).addSink(new DiscardingSink<>());
        IllegalStateException e = assertThrows(IllegalStateException.class, env::getStreamGraph);
        assertTrue(e.getMessage(), e.getMessage().contains("UNBOUNDED"));
    }

    /** One historian sample whose roles carry {@code qualityNative} as the reader labels them. */
    private static CplmNormalizedSample historianRow(long ts, String qualityNative) {
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = "FIC10302";
        s.eventTsMs = ts;
        s.quality = "GOOD";
        com.ams.flink.cplm.contract.RoleObservation pv = new com.ams.flink.cplm.contract.RoleObservation();
        pv.role = "pv";
        pv.quality = "GOOD";
        pv.qualityNative = qualityNative;
        s.roles.put("pv", pv);
        return s;
    }

    /**
     * CHG-232: the historian stores quality now (Task 1.6), so a replay window says HISTORIAN_QUALITY_ASSUMED only when
     * one of its rows had none (a device without the measurement, or a row older than it) - not for every historian run.
     */
    @Test
    public void historianQualityFlagOnlyWhenARowWasAssumed() {
        java.util.List<CplmNormalizedSample> stored = java.util.Arrays.asList(historianRow(1L, "GOOD"), historianRow(2L, "BAD"));
        java.util.List<CplmNormalizedSample> mixed = java.util.Arrays.asList(historianRow(1L, "GOOD"),
                historianRow(2L, IotDbBoundedSource.QUALITY_PROTOCOL));
        CplmGateResult a = new CplmGateResult();
        CplmHistoricalReplayJob.stampQualityAssumption(a, stored);
        assertTrue("every row stored its quality: no flag", !a.observabilityFlags.contains(IotDbBoundedSource.OBSERVABILITY_FLAG));
        CplmGateResult b = new CplmGateResult();
        CplmHistoricalReplayJob.stampQualityAssumption(b, mixed);
        CplmHistoricalReplayJob.stampQualityAssumption(b, mixed);
        assertEquals("one assumed row: flagged, once", 1,
                b.observabilityFlags.stream().filter(IotDbBoundedSource.OBSERVABILITY_FLAG::equals).count());
        assertTrue(IotDbBoundedSource.qualityAssumed(mixed));
    }
}
