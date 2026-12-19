package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.response.metrics.EventDataset;

import java.io.Serializable;

/**
 * CHG-365 (loop types Phase 5, item 5.6): one split-range side's validation holdout - the previous usable event modelled on
 * that side and its applied input before the step (SplitRangeSides: one model history per side, never across sides). Keyed
 * map state of the Response job ({@link SplitRangeSides#holdoutKey} SIDE_A / SIDE_B), new in Phase 5, created empty and written
 * only for a split-range controller with split points; the loop's single holdout is untouched by it.
 *
 * A Flink POJO copy of the {@link EventDataset} (which has final fields and no no-arg constructor): no Kryo, POJO schema
 * evolution.
 */
public class TypeHoldout implements Serializable {
    private static final long serialVersionUID = 1L;

    public double[] t, y, r, u;
    public boolean[] valid;
    public double t0, tEnd, u0;

    public TypeHoldout() {
    }

    public static TypeHoldout of(EventDataset d, double u0) {
        TypeHoldout h = new TypeHoldout();
        h.t = d.t;
        h.y = d.y;
        h.r = d.r;
        h.u = d.u;
        h.valid = d.valid;
        h.t0 = d.t0;
        h.tEnd = d.tEnd;
        h.u0 = u0;
        return h;
    }

    /** The held dataset; null when there is none (the side's first modelled event has no holdout). */
    public static EventDataset dataset(TypeHoldout h) {
        return h == null || h.t == null ? null : new EventDataset(h.t, h.y, h.r, h.u, h.valid, h.t0, h.tEnd);
    }

    public static Double u0(TypeHoldout h) {
        return h == null ? null : h.u0;
    }
}
