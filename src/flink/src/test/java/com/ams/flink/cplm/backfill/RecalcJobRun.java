package com.ams.flink.cplm.backfill;

import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.datastream.SingleOutputStreamOperator;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.util.CloseableIterator;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.backfill.GoldenDay.M;

/**
 * CHG-235 test support: one recalculation run's outputs - the gate rows and the three side outputs (evidence, System
 * Response events, condition events) - from the real BATCH job graph, or from {@link RecalcLoopFn} alone.
 */
final class RecalcJobRun {
    final List<String> rows = new ArrayList<>();
    final List<String> evidence = new ArrayList<>();
    final List<String> responses = new ArrayList<>();
    final List<String> conditions = new ArrayList<>();

    /** The real BATCH job graph ({@code build} and its side outputs), every output collected, each tagged on the way. */
    static RecalcJobRun job(String[] args, List<String> registry) throws Exception {
        RecalcPlan p = RecalcPlan.fromArgs(ParameterTool.fromArgs(args), Collections.emptyMap());
        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        SingleOutputStreamOperator<String> recalculated = CplmBackfillRecalcJob.build(env, p, registry, new FakeHistorian(true));
        DataStream<String> all = recalculated.map(j -> "R" + j).returns(Types.STRING)
                .union(CplmBackfillRecalcJob.evidence(recalculated).map(j -> "E" + j).returns(Types.STRING),
                        CplmBackfillRecalcJob.responses(recalculated).map(j -> "S" + j).returns(Types.STRING),
                        CplmBackfillRecalcJob.conditions(recalculated).map(j -> "C" + j).returns(Types.STRING));
        RecalcJobRun out = new RecalcJobRun();
        try (CloseableIterator<String> it = all.executeAndCollect()) {
            while (it.hasNext()) out.add(it.next());
        }
        return out;
    }

    /** {@link RecalcLoopFn} alone (the operator's code) over every loop of the plan, in plan order. */
    static RecalcJobRun operator(RecalcPlan p, List<String> registry) throws Exception {
        RecalcLoopFn fn = new RecalcLoopFn(p, registry, new FakeHistorian(true));
        fn.open(new Configuration());
        RecalcJobRun out = new RecalcJobRun();
        for (String loop : p.loopIds()) fn.recalculate(loop, out.rows::add, out.evidence::add, out.responses::add, out.conditions::add);
        return out;
    }

    private void add(String tagged) {
        String json = tagged.substring(1);
        switch (tagged.charAt(0)) {
            case 'R': rows.add(json); break;
            case 'E': evidence.add(json); break;
            case 'S': responses.add(json); break;
            default: conditions.add(json);
        }
    }

    static List<ObjectNode> parsed(List<String> json) throws Exception {
        List<ObjectNode> out = new ArrayList<>();
        for (String j : json) out.add((ObjectNode) M.readTree(j));
        return out;
    }
}
