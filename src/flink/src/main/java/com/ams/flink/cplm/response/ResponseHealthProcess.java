package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.health.LoopHealthContextRecord;
import com.ams.flink.cplm.response.cascade.PairModelNote;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.streaming.api.functions.co.KeyedCoProcessFunction;
import org.apache.flink.util.Collector;

/**
 * CHG-308 (loop types H2 design section 9): the live Response operator with the instrument-health context joined in. Input 1
 * is the loop's samples (and its cascade partner's, CHG-290) keyed by loop; input 2 is the loop's health context records keyed
 * by loop. The work is the one-input {@link CplmResponseAnalysisJob.ResponseProcessFunction}, run inside this operator with
 * this operator's runtime context, so its keyed state, metrics and side outputs are the same; the health records are kept in its
 * {@code responseHealth} map and read through {@link ResponseHealthGate}.
 */
public class ResponseHealthProcess extends KeyedCoProcessFunction<String, CplmNormalizedSample, LoopHealthContextRecord, String> {
    private final CplmResponseAnalysisJob.ResponseProcessFunction inner;

    public ResponseHealthProcess(ResponseJobConfig cfg, String purpose, String analysisRunId) {
        this.inner = new CplmResponseAnalysisJob.ResponseProcessFunction(cfg, purpose, analysisRunId);
    }

    @Override
    public void open(Configuration parameters) throws Exception {
        inner.setRuntimeContext(getRuntimeContext());
        inner.open(parameters);
    }

    @Override
    public void processElement1(CplmNormalizedSample s, Context ctx, Collector<String> out) throws Exception {
        inner.step(s, ctx.timerService().currentProcessingTime(), out, new CplmResponseAnalysisJob.ResponseProcessFunction.Side() {
            @Override
            public void evidence(String record) {
                ctx.output(CplmResponseAnalysisJob.ResponseProcessFunction.EVIDENCE, record);
            }

            @Override
            public void pairNote(PairModelNote note) {
                ctx.output(CplmResponseAnalysisJob.ResponseProcessFunction.PAIR_NOTES, note);
            }
        });
    }

    @Override
    public void processElement2(LoopHealthContextRecord r, Context ctx, Collector<String> out) throws Exception {
        inner.onHealthRecord(r);
    }
}
