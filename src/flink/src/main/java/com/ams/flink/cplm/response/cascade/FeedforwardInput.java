package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.contract.RoleObservation;

/**
 * CHG-295 (loop types Phase 3, item 3.5 - structure only): feedforward as a second input of the System Response model.
 * The loop's output moves on purpose with the feedforward signal (SME note 2.2), so a response event is modelled against the
 * feedback input only while the feedforward part is quiet; when it moved by more than its band during the event, the event
 * is a two-input response the single-input estimators cannot separate (censor {@link #CENSOR_MOVED}) until a two-input
 * method exists.
 *
 * The signal is a member signal of Phase 5 (role {@link #ROLE} on the sample's role map, mapped through ingestion); until it
 * is mapped {@link #value} is NaN and nothing changes. Not wired in this release.
 */
public final class FeedforwardInput {
    /** The sample role the feedforward signal arrives under (Phase 5 member signal). */
    public static final String ROLE = "ff";
    public static final String CENSOR_MOVED = "FEEDFORWARD_MOVED";

    private FeedforwardInput() {
    }

    /** The feedforward signal on a sample; NaN when it is not mapped or not usable. */
    public static double value(CplmNormalizedSample s) {
        RoleObservation o = s == null ? null : s.role(ROLE);
        return o == null || !o.isGood() || o.value == null || !Double.isFinite(o.value) ? Double.NaN : o.value;
    }

    /** True when the feedforward signal moved more than {@code bandEu} (peak to peak) over the values given; false without one. */
    public static boolean moved(double[] ff, double bandEu) {
        if (ff == null) return false;
        double lo = Double.POSITIVE_INFINITY, hi = Double.NEGATIVE_INFINITY;
        for (double v : ff) {
            if (!Double.isFinite(v)) continue;
            lo = Math.min(lo, v);
            hi = Math.max(hi, v);
        }
        return hi > lo && hi - lo > bandEu;
    }
}
