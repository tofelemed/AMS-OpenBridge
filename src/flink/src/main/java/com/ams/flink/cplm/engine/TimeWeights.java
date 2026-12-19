package com.ams.flink.cplm.engine;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.List;
import java.util.Locale;

/**
 * CHG-424 (SME review R02 15.3 / E16 / T35, item M12): duration weights for irregular updates. A value reported by exception
 * (acquisition contract RBE or SAMPLE_HOLD) stays valid until the next value arrives; its weight is that hold duration,
 * truncated at the window end. Time before the first value in the window, and any time a value is not held, is UNOBSERVED:
 * it is not in the denominator and is published as such ({@link #observedSeconds}), never silently filled.
 *
 * <p>E16: values 10, 20, 30 at t = 0, 1, 4 s, valid until t = 10 s: holds 1, 3, 6 s, time mean
 * (10x1 + 20x3 + 30x6) / 10 = 25 (the sample mean would be 20).
 *
 * <p>Scope (the parity rule): a PERIODIC acquisition contract - every loop today, the historian's regular 5 s grid - keeps
 * equal weights ({@link #of} returns null), so its numbers are exactly the sample-count numbers they were. A declared hold
 * validity shorter than the next sample is not part of the loop model yet: a hold ends at the next value or the window end.
 */
public final class TimeWeights {

    private TimeWeights() {
    }

    /** Whether {@code p}'s acquisition contract reports values irregularly (by exception / sample-and-hold). */
    public static boolean irregular(CplmLoopDynamicsProfile p) {
        String mode = p == null || p.acquisitionMode == null ? "PERIODIC" : p.acquisitionMode.trim().toUpperCase(Locale.ROOT);
        return "RBE".equals(mode) || "SAMPLE_HOLD".equals(mode);
    }

    /**
     * The hold duration (s) of each of {@code samples} (event-time order, all inside the window) up to the next sample or
     * {@code windowEndMs}; null when the contract is periodic (equal weights) or there are no samples.
     */
    public static double[] of(List<CplmNormalizedSample> samples, long windowEndMs, CplmLoopDynamicsProfile p) {
        if (!irregular(p) || samples == null || samples.isEmpty()) return null;
        int n = samples.size();
        double[] w = new double[n];
        for (int i = 0; i < n; i++) {
            long from = samples.get(i).eventTsMs;
            long to = i < n - 1 ? samples.get(i + 1).eventTsMs : windowEndMs;
            w[i] = Math.max(0L, Math.min(to, windowEndMs) - from) / 1000.0;
        }
        return w;
    }

    /** The sum of {@code w} (the observed seconds); 0 for null. */
    public static double observedSeconds(double[] w) {
        double s = 0;
        if (w != null) for (double x : w) s += x;
        return s;
    }

    /** Weighted mean of |x|; NaN when no weight. */
    public static double meanAbs(double[] x, double[] w) {
        double num = 0, den = 0;
        for (int i = 0; i < x.length; i++) {
            num += Math.abs(x[i]) * w[i];
            den += w[i];
        }
        return den > 0 ? num / den : Double.NaN;
    }

    /** Weighted mean of x squared; NaN when no weight. */
    public static double meanSq(double[] x, double[] w) {
        double num = 0, den = 0;
        for (int i = 0; i < x.length; i++) {
            num += x[i] * x[i] * w[i];
            den += w[i];
        }
        return den > 0 ? num / den : Double.NaN;
    }

    /** Weighted mean of x; NaN when no weight. */
    public static double mean(double[] x, double[] w) {
        double num = 0, den = 0;
        for (int i = 0; i < x.length; i++) {
            num += x[i] * w[i];
            den += w[i];
        }
        return den > 0 ? num / den : Double.NaN;
    }

    /** The weighted share of {@code mask}; NaN when no weight. */
    public static double share(boolean[] mask, double[] w) {
        double num = 0, den = 0;
        for (int i = 0; i < mask.length; i++) {
            if (mask[i]) num += w[i];
            den += w[i];
        }
        return den > 0 ? num / den : Double.NaN;
    }
}
