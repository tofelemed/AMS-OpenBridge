package com.ams.flink.cplm.response.cascade;

import org.apache.flink.api.common.state.ValueState;
import org.apache.flink.api.common.state.ValueStateDescriptor;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.streaming.api.functions.KeyedProcessFunction;
import org.apache.flink.util.Collector;

import java.io.Serializable;

/**
 * CHG-292 (loop types Phase 3, items 3.3 and 3.4): the pair stage of the Response job, keyed by structure id. It keeps each
 * role's newest model ({@link Slot}: the newest VALIDATED one, else the newest CANDIDATE), and whenever the pair it would
 * report changes, sends one {@link PairResponseRecord}: inner first (no ratio without the slave's model), then the outer
 * model (the master's, captured only while the cascade was closed), the speed ratio with the not-resolvable rule.
 * Keyed state: two {@link Slot} POJOs and the last record's key (a re-delivered note sends nothing).
 */
public final class PairResponseFunction extends KeyedProcessFunction<String, PairModelNote, String> {
    private static final long serialVersionUID = 1L;

    /** One role's models: the newest validated and the newest candidate (a POJO). */
    public static class Slot implements Serializable {
        private static final long serialVersionUID = 1L;
        public PairModelNote validated, candidate;

        public Slot() {
        }

        /** True when the note changed what this slot holds. */
        public boolean offer(PairModelNote n) {
            if (n.validated()) {
                if (validated != null && validated.t0Ms > n.t0Ms) return false;
                if (validated != null && n.eventId.equals(validated.eventId) && validated.t0Ms == n.t0Ms) return false;
                validated = n;
                return true;
            }
            if (candidate != null && candidate.t0Ms > n.t0Ms) return false;
            if (candidate != null && n.eventId.equals(candidate.eventId)) return false;
            candidate = n;
            return true;
        }

        public PairModelNote best() {
            return validated != null ? validated : candidate;
        }
    }

    private transient ValueState<Slot> inner, outer;
    private transient ValueState<String> lastKey;

    @Override
    public void open(Configuration parameters) {
        inner = getRuntimeContext().getState(new ValueStateDescriptor<>("cascadePairInner", TypeInformation.of(Slot.class)));
        outer = getRuntimeContext().getState(new ValueStateDescriptor<>("cascadePairOuter", TypeInformation.of(Slot.class)));
        lastKey = getRuntimeContext().getState(new ValueStateDescriptor<>("cascadePairLastKey", String.class));
    }

    @Override
    public void processElement(PairModelNote n, Context ctx, Collector<String> out) throws Exception {
        boolean isInner = "SLAVE".equals(n.role);
        ValueState<Slot> st = isInner ? inner : outer;
        Slot slot = st.value() == null ? new Slot() : st.value();
        if (!slot.offer(n)) return;
        st.update(slot);
        String record = next(n.structureId, inner.value() == null ? null : inner.value().best(),
                outer.value() == null ? null : outer.value().best(), lastKey.value());
        if (record == null) return;
        lastKey.update(key(inner.value() == null ? null : inner.value().best(), outer.value() == null ? null : outer.value().best()));
        out.collect(record);
    }

    /** The record for this pair of models, or null when it is the one sent last (same two events). Pure (the test seam). */
    public static String next(String structureId, PairModelNote in, PairModelNote outModel, String previousKey) {
        String k = key(in, outModel);
        if (k.equals(previousKey)) return null;
        return PairResponseRecord.toJson(structureId, in, outModel, SpeedRatio.of(in, outModel));
    }

    static String key(PairModelNote in, PairModelNote outModel) {
        return (in == null ? "-" : in.eventId + ":" + in.modelState) + "|" + (outModel == null ? "-" : outModel.eventId + ":" + outModel.modelState);
    }
}
