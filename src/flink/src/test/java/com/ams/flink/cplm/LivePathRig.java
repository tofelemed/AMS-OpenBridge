package com.ams.flink.cplm;

import com.ams.flink.cplm.condition.ConditionEvent;
import com.ams.flink.cplm.condition.CplmConditionStreamJob;
import com.ams.flink.cplm.config.PropertyReaders;
import com.ams.flink.cplm.evidence.EvidencePolicy;
import com.ams.flink.cplm.fusion.FusionSideInput;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.streaming.api.operators.KeyedProcessOperator;
import org.apache.flink.streaming.api.operators.co.KeyedCoProcessOperator;
import org.apache.flink.streaming.api.watermark.Watermark;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.AbstractStreamOperatorTestHarness;
import org.apache.flink.streaming.util.BroadcastOperatorTestHarness;
import org.apache.flink.streaming.util.KeyedOneInputStreamOperatorTestHarness;
import org.apache.flink.streaming.util.KeyedTwoInputStreamOperatorTestHarness;
import org.apache.flink.streaming.util.ProcessFunctionTestHarnesses;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.List;

/**
 * CHG-232 test support: the LIVE CPLM path from the samples topic to the gate-results topic, every stage the real
 * operator in a test harness, wired the way the job graphs wire them:
 * <ul>
 *   <li>Long job: parse + quality filter, {@code SampleProfileBroadcastFn} (registry + effective bundle), the peer
 *       fan-out, {@code LongDiagnosticsProcessFunction} keyed by {@link CplmPeerFanoutSupport#windowKey};</li>
 *   <li>the long topic: each long result crosses as JSON;</li>
 *   <li>Condition job: its own parse + filter + profile join, {@code ConditionProcessFunction} keyed by loop;</li>
 *   <li>Fusion job: {@code LongProfileBroadcastFn} (profile at the window end + registry evidence flags), then
 *       {@code GateFusionProcess} with the conditions as its keyed side input (12h / 24h, the default kinds).</li>
 * </ul>
 * CHG-232 (3.2b): optionally with an evidence policy, the two jobs' evidence side outputs are kept as well.
 * One tuple at a time, in time order: the Long job's clock moves to the tuple's time after the tuple, and the tuple's
 * condition events reach the fusion job after that - so a mark's verdict sees the conditions of the samples before it.
 */
public final class LivePathRig implements AutoCloseable {
    private static final ObjectMapper M = new ObjectMapper();
    private final BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> longProfiles;
    private final BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> fanout;
    private final BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> conditionProfiles;
    private final BroadcastOperatorTestHarness<CplmLongDiagnosticsResult, String, CplmLongDiagnosticsResult> fusionProfiles;
    private final KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> longJob;
    private final KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, String> conditions;
    private final KeyedTwoInputStreamOperatorTestHarness<String, CplmLongDiagnosticsResult, FusionSideInput, CplmGateResult> fusion;
    private final List<String> verdicts = new ArrayList<>();
    private long clock = Long.MIN_VALUE;

    /** {@code control}: the registry envelopes and gate-config records, in topic order (every control stream sees all). */
    public LivePathRig(String site, String gateConfigKey, List<String> control) throws Exception {
        this(site, gateConfigKey, control, new EvidencePolicy(EvidencePolicy.Mode.NONE));
    }

    /** CHG-232 (3.2b): with the Long and Fusion jobs' evidence policy ({@link #evidence()}); NONE = no evidence. */
    public LivePathRig(String site, String gateConfigKey, List<String> control, EvidencePolicy evidence) throws Exception {
        longProfiles = ProcessFunctionTestHarnesses.forBroadcastProcessFunction(
                new CplmParameterSetBroadcastSupport.SampleProfileBroadcastFn(cfg(PropertyReaders.LONG, site, gateConfigKey)),
                CplmParameterSetBroadcastSupport.PROFILE_STATE);
        fanout = ProcessFunctionTestHarnesses.forBroadcastProcessFunction(
                new CplmPeerFanoutSupport.PeerFanoutFn(), CplmParameterSetBroadcastSupport.PROFILE_STATE);
        conditionProfiles = ProcessFunctionTestHarnesses.forBroadcastProcessFunction(
                new CplmParameterSetBroadcastSupport.SampleProfileBroadcastFn(cfg("AMS - CPLM Condition Engine", site, gateConfigKey)),
                CplmParameterSetBroadcastSupport.PROFILE_STATE);
        fusionProfiles = ProcessFunctionTestHarnesses.forBroadcastProcessFunction(
                new CplmParameterSetBroadcastSupport.LongProfileBroadcastFn(cfg(PropertyReaders.FUSION, site, gateConfigKey)),
                CplmParameterSetBroadcastSupport.PROFILE_STATE);
        for (String record : control) {
            longProfiles.processBroadcastElement(record, 0L);
            fanout.processBroadcastElement(record, 0L);
            conditionProfiles.processBroadcastElement(record, 0L);
            fusionProfiles.processBroadcastElement(record, 0L);
        }
        requireAcks(longProfiles);
        requireAcks(conditionProfiles);
        requireAcks(fusionProfiles);

        longJob = new KeyedOneInputStreamOperatorTestHarness<>(new KeyedProcessOperator<>(
                new CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction(evidence)),
                CplmPeerFanoutSupport::windowKey, Types.STRING);
        longJob.setStateBackend(new HashMapStateBackend());
        longJob.open();
        conditions = new KeyedOneInputStreamOperatorTestHarness<>(new KeyedProcessOperator<>(
                new CplmConditionStreamJob.ConditionProcessFunction()), s -> s.loopId, Types.STRING);
        conditions.setStateBackend(new HashMapStateBackend());
        conditions.open();
        fusion = new KeyedTwoInputStreamOperatorTestHarness<>(new KeyedCoProcessOperator<>(
                new CplmGateFusionStreamJob.GateFusionProcess(new HashSet<>(Arrays.asList("12h", "24h")), evidence)),
                l -> l.loopId, s -> s.loopId(), Types.STRING);
        fusion.setStateBackend(new HashMapStateBackend());
        fusion.open();
    }

    static CplmJobConfig cfg(String jobName, String site, String key) {
        return CplmJobConfig.fromArgs(new String[]{"--job-name", jobName, "--gate-config-key", key, "--site", site});
    }

    /** Every PREPARE / APPLY the control plane sent was acknowledged - the live jobs really run under the bundle. */
    static void requireAcks(BroadcastOperatorTestHarness<?, String, ?> h) throws Exception {
        if (h.getSideOutput(CplmParameterSetBroadcastSupport.ACKS) == null) return;
        for (StreamRecord<String> ack : h.getSideOutput(CplmParameterSetBroadcastSupport.ACKS)) {
            String kind = M.readTree(ack.getValue()).path("record_kind").asText();
            if (!"ACK".equals(kind)) throw new IllegalStateException("the live job refused a gate-config record: " + ack.getValue());
        }
    }

    /**
     * CHG-344 test support: a control record (registry envelope, gate-config record) arriving mid-stream - every control
     * stream sees it before the next tuple, as when the registry confirms a structure while the data flows.
     */
    public void control(String record) throws Exception {
        longProfiles.processBroadcastElement(record, 0L);
        fanout.processBroadcastElement(record, 0L);
        conditionProfiles.processBroadcastElement(record, 0L);
        fusionProfiles.processBroadcastElement(record, 0L);
        requireAcks(longProfiles);
        requireAcks(conditionProfiles);
        requireAcks(fusionProfiles);
    }

    /** One live tuple (the samples topic's JSON) through the Long and Condition jobs, the clock moved to its time. */
    public void tuple(String json) throws Exception {
        CplmNormalizedSample s = CplmNormalizedSample.fromJson(json);
        if (s.isValid) {                                                    // CplmIngestPipeline's quality filter
            longProfiles.processElement(s, s.eventTsMs);
            for (CplmNormalizedSample stamped : drain(longProfiles)) {
                fanout.processElement(stamped, stamped.eventTsMs);
                for (CplmNormalizedSample f : drain(fanout)) longJob.processElement(new StreamRecord<>(f, f.eventTsMs));
            }
        }
        clock(s.eventTsMs);
        CplmNormalizedSample c = CplmNormalizedSample.fromJson(json);      // the Condition job parses its own copy
        if (!c.isValid) return;
        conditionProfiles.processElement(c, c.eventTsMs);
        for (CplmNormalizedSample stamped : drain(conditionProfiles)) {
            conditions.processElement(new StreamRecord<>(stamped, stamped.eventTsMs));
            for (String event : drain(conditions)) {
                ConditionEvent e = ConditionEvent.fromJson(event);         // the condition topic, parsed and filtered as fusion does
                if (e != null && e.loopId != null && !e.loopId.isEmpty()) fusion.processElement2(new StreamRecord<>(FusionSideInput.of(e), 0L));
            }
        }
    }

    /** The Long job's watermark: due marks fire, each result crosses the long topic as JSON and is fused. */
    public void clock(long watermark) throws Exception {
        if (watermark <= clock) return;
        clock = watermark;
        longJob.processWatermark(new Watermark(watermark));
        for (CplmLongDiagnosticsResult r : drain(longJob)) {
            CplmLongDiagnosticsResult parsed = CplmLongDiagnosticsResult.fromJson(r.toJson());
            if (parsed == null || parsed.loopId == null || parsed.loopId.isEmpty()) continue;
            fusionProfiles.processElement(parsed, parsed.windowEndMs);
            for (CplmLongDiagnosticsResult l : drain(fusionProfiles)) {
                fusion.processElement1(new StreamRecord<>(l, l.windowEndMs));
                for (CplmGateResult g : drain(fusion)) verdicts.add(g.toJson());
            }
        }
    }

    /** The gate-results topic's records so far, in emission order. */
    public List<String> verdicts() {
        return new ArrayList<>(verdicts);
    }

    /** CHG-232 (3.2b): the evidence topic's records so far - the Long job's, then the Fusion job's, each in emission order. */
    public List<String> evidence() {
        List<String> out = new ArrayList<>();
        for (java.util.Collection<StreamRecord<String>> side : Arrays.asList(
                longJob.getSideOutput(CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction.EVIDENCE),
                fusion.getSideOutput(CplmGateFusionStreamJob.GateFusionProcess.EVIDENCE))) {
            if (side != null) for (StreamRecord<String> r : side) out.add(r.getValue());
        }
        return out;
    }

    static <T> List<T> drain(AbstractStreamOperatorTestHarness<T> h) {
        List<T> out = h.extractOutputValues();
        h.getOutput().clear();
        return out;
    }

    @Override
    public void close() throws Exception {
        for (AbstractStreamOperatorTestHarness<?> h : Arrays.<AbstractStreamOperatorTestHarness<?>>asList(
                longProfiles, fanout, conditionProfiles, fusionProfiles, longJob, conditions, fusion)) {
            if (h != null) h.close();
        }
    }
}
