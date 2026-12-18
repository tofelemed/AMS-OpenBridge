package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmNormalizedSample;
import org.apache.flink.api.common.functions.FlatMapFunction;
import org.apache.flink.util.Collector;

/**
 * CHG-290 (loop types Phase 3): the Response job's partner side-input. Every sample passes through as it is (the same
 * object); a sample of a confirmed cascade member is also copied to its partner's key ({@code peerCopy(partner)}), so the
 * master's key sees the slave's mode and the slave's key the master's. Stateless; the partner comes from the sample's own
 * {@code loopStructure} (a cascade is symmetric: the registry publishes both members), so no broadcast state is needed.
 * A loop in no cascade emits exactly its own sample - its stream is unchanged.
 */
public final class CascadePartnerFanout implements FlatMapFunction<CplmNormalizedSample, CplmNormalizedSample> {
    private static final long serialVersionUID = 1L;

    @Override
    public void flatMap(CplmNormalizedSample s, Collector<CplmNormalizedSample> out) {
        out.collect(s);
        CascadeRole r = CascadeRole.of(s);
        if (r != null && !r.partnerLoopId.equals(s.loopId)) out.collect(s.peerCopy(r.partnerLoopId));
    }

    /** The key a sample lands under: the loop it is a partner copy for, else its own loop. */
    public static String key(CplmNormalizedSample s) {
        return s.peerOfLoopId != null ? s.peerOfLoopId : s.loopId;
    }
}
