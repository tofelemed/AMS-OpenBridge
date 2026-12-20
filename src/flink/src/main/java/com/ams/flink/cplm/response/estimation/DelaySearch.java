package com.ams.flink.cplm.response.estimation;

/**
 * CHG-445 (lab run 6, 20 Dec): how the closed-loop prediction-error estimators compare their dead-time candidates.
 *
 * <p>Each delay nk is fitted on the samples its regressors reach (from {@code nk + 3}), so its objective, the sum of squared
 * one-step errors, runs over {@code n - nk - 3} samples: the larger the delay, the fewer errors summed. Ranked on that sum, a
 * delay near the end of the event won whatever the data said (lab: dead time 582.5 s on a 600 s window, 316 s on a 235 s
 * servo step, gains 5-50 times the plant's). The fit of each delay is unchanged; the delays are now RANKED on one common
 * sample range - from {@link #COMMON_START}, where the delay-0 fit starts - with the input before the record held at its
 * first sample (the capture's pre-support is the steady state before the event). For delay 0 the score is its objective.
 *
 * <p>A best delay on the last delay searched (the dead-time bound, or the event's end) or a time constant at the declared
 * maximum is where the search stopped, not an identified value: {@link #atBound} marks the candidate, and the evaluator
 * publishes no model (CHG-440, MODEL_NOT_IDENTIFIED / PARAMETER_AT_BOUND).
 */
final class DelaySearch {
    /** The first sample every delay's one-step error exists for: the delay-0 start of both estimators (orders 0..2, two input terms). */
    static final int COMMON_START = 3;

    private DelaySearch() {
    }

    /** The input at index ix, the first sample's value before the record (the pre-support's steady state). */
    static double input(double[] u, int ix) {
        return ix >= 0 ? u[ix] : u[0];
    }

    static double sumOfSquares(double[] r) {
        double s = 0;
        for (double x : r) s += x * x;
        return s;
    }

    /** True when the delay is the last one searched (edgeNk &gt; 0) or the time constant is at the declared maximum. */
    static boolean atBound(int nk, int edgeNk, double tauS, EstimatorSettings s) {
        boolean thetaEdge = edgeNk > 0 && nk >= edgeNk;
        boolean tauEdge = Double.isFinite(tauS) && tauS >= s.tauMaxS * (1 - s.boundsHitFraction);
        return thetaEdge || tauEdge;
    }
}
