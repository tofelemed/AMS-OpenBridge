package com.ams.flink.cplm;

import com.ams.flink.cplm.condition.CplmConditionStreamJob;
import com.ams.flink.cplm.config.PropertyReaders;
import com.ams.flink.cplm.response.CplmResponseAnalysisJob;
import com.ams.flink.cplm.response.ResponseJobConfig;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.streaming.api.operators.KeyedProcessOperator;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.BroadcastOperatorTestHarness;
import org.apache.flink.streaming.util.KeyedOneInputStreamOperatorTestHarness;
import org.apache.flink.streaming.util.ProcessFunctionTestHarnesses;

import java.util.ArrayList;
import java.util.List;

/**
 * CHG-235 test support: the LIVE per-sample event jobs, each stage the real operator in a test harness, wired as the job
 * graphs wire them (CplmIngestPipeline: parse, the quality filter, {@code SampleProfileBroadcastFn} with the registry and
 * the effective bundle, each job its own copy):
 * <ul>
 *   <li>Condition job: {@code ConditionProcessFunction} keyed by loop - the condition topic's records;</li>
 *   <li>Response job: {@code ResponseProcessFunction} with the live job's settings (the plant passes no --g12-*), keyed by
 *       loop - the response topic's records. Its processing time is set to each sample's event time before the sample,
 *       as if every sample arrived on time: a result's emitted_at_ms is then the closing sample's time.</li>
 * </ul>
 * One tuple at a time, in time order.
 */
public final class LiveEventRig implements AutoCloseable {
    private final BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> conditionProfiles;
    private final BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> responseProfiles;
    private final KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, String> conditions;
    private final KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, String> responses;
    private final List<String> conditionRecords = new ArrayList<>();
    private final List<String> responseRecords = new ArrayList<>();

    /** {@code control}: the registry envelopes and gate-config records, in topic order. */
    public LiveEventRig(String site, String gateConfigKey, List<String> control) throws Exception {
        conditionProfiles = ProcessFunctionTestHarnesses.forBroadcastProcessFunction(
                new CplmParameterSetBroadcastSupport.SampleProfileBroadcastFn(LivePathRig.cfg(PropertyReaders.CONDITION, site, gateConfigKey)),
                CplmParameterSetBroadcastSupport.PROFILE_STATE);
        responseProfiles = ProcessFunctionTestHarnesses.forBroadcastProcessFunction(
                new CplmParameterSetBroadcastSupport.SampleProfileBroadcastFn(LivePathRig.cfg(PropertyReaders.RESPONSE, site, gateConfigKey)),
                CplmParameterSetBroadcastSupport.PROFILE_STATE);
        for (String record : control) {
            conditionProfiles.processBroadcastElement(record, 0L);
            responseProfiles.processBroadcastElement(record, 0L);
        }
        LivePathRig.requireAcks(conditionProfiles);
        LivePathRig.requireAcks(responseProfiles);
        conditions = new KeyedOneInputStreamOperatorTestHarness<>(new KeyedProcessOperator<>(
                new CplmConditionStreamJob.ConditionProcessFunction()), s -> s.loopId, Types.STRING);
        conditions.setStateBackend(new HashMapStateBackend());
        conditions.open();
        responses = new KeyedOneInputStreamOperatorTestHarness<>(new KeyedProcessOperator<>(
                new CplmResponseAnalysisJob.ResponseProcessFunction(ResponseJobConfig.fromArgs(new String[0]), "LIVE", "")),
                s -> s.loopId, Types.STRING);
        responses.setStateBackend(new HashMapStateBackend());
        responses.open();
    }

    /** One live tuple (the samples topic's JSON) through both jobs. */
    public void tuple(String json) throws Exception {
        CplmNormalizedSample c = CplmNormalizedSample.fromJson(json);
        if (c.isValid) {                                                    // CplmIngestPipeline's quality filter
            conditionProfiles.processElement(c, c.eventTsMs);
            for (CplmNormalizedSample stamped : LivePathRig.drain(conditionProfiles)) {
                conditions.processElement(new StreamRecord<>(stamped, stamped.eventTsMs));
                conditionRecords.addAll(LivePathRig.drain(conditions));
            }
        }
        CplmNormalizedSample r = CplmNormalizedSample.fromJson(json);      // the Response job parses its own copy
        if (!r.isValid) return;
        responseProfiles.processElement(r, r.eventTsMs);
        for (CplmNormalizedSample stamped : LivePathRig.drain(responseProfiles)) {
            responses.setProcessingTime(stamped.eventTsMs);                // the sample arrives on time
            responses.processElement(new StreamRecord<>(stamped, stamped.eventTsMs));
            responseRecords.addAll(LivePathRig.drain(responses));
        }
    }

    /** The condition topic's records so far (OPEN, UPDATE and CLOSED), in emission order. */
    public List<String> conditions() {
        return new ArrayList<>(conditionRecords);
    }

    /** The response topic's records so far, in emission order. */
    public List<String> responses() {
        return new ArrayList<>(responseRecords);
    }

    @Override
    public void close() throws Exception {
        conditionProfiles.close();
        responseProfiles.close();
        conditions.close();
        responses.close();
    }
}
