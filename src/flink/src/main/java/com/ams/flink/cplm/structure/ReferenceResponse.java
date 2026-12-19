package com.ams.flink.cplm.structure;

import java.io.Serializable;

/**
 * R02 M2 (CHG-395, SME review R02 section 5, E02, T07): a healthy follower lags its moving set point by design - a ramp
 * through a closed loop with delay 2 s and time constant 3 s keeps a 5 EU service error - so the follow check judges the
 * MODEL RESIDUAL (PV - predicted PV) when a qualified inner reference-response model exists, and keeps the service error
 * (SP - PV) beside it. Without such a model the follow result stays an observation with candidate explanations, never a
 * named tuning or capacity cause.
 *
 * <p>The model is the closed-loop reference response SP -> PV, {@code exp(-theta s) / (tau s + 1)} with unit gain (a loop
 * with integral action). Pending (D14): the Response job identifies the slave's process model (input = its own output),
 * not this reference response, so no producer fills {@link PairMeasures.Scale#innerReference} yet and the follow check
 * runs on the service error, as before.
 */
public final class ReferenceResponse implements Serializable {
    private static final long serialVersionUID = 1L;

    public final double deadTimeS, timeConstantS;

    public ReferenceResponse(double deadTimeS, double timeConstantS) {
        this.deadTimeS = Math.max(0, deadTimeS);
        this.timeConstantS = Math.max(0, timeConstantS);
    }

    /**
     * The predicted PV at each instant of {@code [from, to)}: the set point delayed by the dead time (linear between
     * samples, the first value before the first sample), through the first-order lag solved exactly for a input that is
     * linear between instants; the prediction starts at the observed {@code pv0}.
     */
    public double[] predict(long[] tsMs, double[] sp, int from, int to, double pv0) {
        double[] out = new double[Math.max(0, to - from)];
        if (out.length == 0) return out;
        double y = pv0, uPrev = delayed(tsMs, sp, from, to, tsMs[from]);
        out[0] = y;
        for (int i = from + 1; i < to; i++) {
            double h = (tsMs[i] - tsMs[i - 1]) / 1000.0;
            double u = delayed(tsMs, sp, from, to, tsMs[i]);
            if (timeConstantS <= 0) {
                y = u;
            } else if (h > 0) {
                double slope = (u - uPrev) / h, e = Math.exp(-h / timeConstantS);
                y = u - timeConstantS * slope + (y - uPrev + timeConstantS * slope) * e;
            }
            out[i - from] = y;
            uPrev = u;
        }
        return out;
    }

    /** The set point at {@code t - deadTime}, linear between samples of [from, to); the first sample's value before it. */
    double delayed(long[] tsMs, double[] sp, int from, int to, long t) {
        double at = t - deadTimeS * 1000.0;
        if (at <= tsMs[from]) return sp[from];
        int lo = from, hi = to - 1;
        if (at >= tsMs[hi]) return sp[hi];
        while (hi - lo > 1) {
            int mid = (lo + hi) >>> 1;
            if (tsMs[mid] <= at) lo = mid; else hi = mid;
        }
        double f = (at - tsMs[lo]) / (double) (tsMs[hi] - tsMs[lo]);
        return sp[lo] + f * (sp[hi] - sp[lo]);
    }
}
