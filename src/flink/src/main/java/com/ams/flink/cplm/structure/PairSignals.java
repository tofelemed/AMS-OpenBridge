package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.engine.OscillationMath;
import com.ams.flink.cplm.engine.SignalMath;

/**
 * CHG-268 (loop types Phase 2, item 2.5): the two signal tools the pair measures need, built on the engine's own maths.
 * {@link #cyclePeriodS} is the engine's "valid oscillation" test (OscillationMath ACF + the profile's band and
 * regularity floor - the rule OscillationMath.resolveValidPeriod applies to G5); {@link #bestLag} is a plain normalised
 * cross-correlation over a bounded lag range (who leads, how late the slave follows).
 */
public final class PairSignals {

    private PairSignals() {
    }

    /** The lag at the peak correlation; lagSamples > 0 = the second series follows the first by that many samples. */
    public static final class Lag {
        public final int lagSamples;
        public final double correlation;

        Lag(int lagSamples, double correlation) {
            this.lagSamples = lagSamples;
            this.correlation = correlation;
        }
    }

    /**
     * The oscillation period of {@code x} (seconds) when the engine would call it a valid cycle - an ACF period inside
     * the profile's band with at least its regularity floor; NaN otherwise (too few samples, flat, irregular).
     */
    public static double cyclePeriodS(double[] x, double tsSec, CplmLoopDynamicsProfile profile) {
        if (x == null || x.length < 64 || !(tsSec > 0) || profile == null) return Double.NaN;
        for (double v : x) if (!Double.isFinite(v)) return Double.NaN;
        double[] centred = SignalMath.subtractMean(SignalMath.linearDetrend(x));
        OscillationMath.AcfResult acf = OscillationMath.computeAcfPeriod(centred, tsSec);
        double period = acf.periodSec();
        boolean valid = period > 0 && profile.isPeriodInBand(period, tsSec) && acf.regularity() >= profile.acfRegularityMin;
        return valid ? period : Double.NaN;
    }

    /** Whether two periods are the same within {@link RoleDefaults#SAME_PERIOD_TOLERANCE} of the longer one. */
    public static boolean samePeriod(double a, double b) {
        if (!(a > 0) || !(b > 0)) return false;
        return Math.abs(a - b) <= RoleDefaults.SAME_PERIOD_TOLERANCE * Math.max(a, b);
    }

    /**
     * The best lag of {@code b} behind {@code a} in [-maxLag, +maxLag] samples (both series mean-removed; non-finite
     * points skipped pairwise). Null when the series are too short, flat, or of different lengths.
     */
    public static Lag bestLag(double[] a, double[] b, int maxLag) {
        if (a == null || b == null || a.length != b.length || a.length < 16) return null;
        int n = a.length;
        double ma = meanFinite(a), mb = meanFinite(b);
        if (!Double.isFinite(ma) || !Double.isFinite(mb)) return null;
        int lim = Math.max(0, Math.min(maxLag, n / 2));
        int bestLag = 0;
        double best = Double.NEGATIVE_INFINITY;
        for (int k = -lim; k <= lim; k++) {
            double sab = 0, saa = 0, sbb = 0;
            int pairs = 0;
            for (int i = Math.max(0, -k); i < n && i + k < n; i++) {
                double x = a[i], y = b[i + k];
                if (!Double.isFinite(x) || !Double.isFinite(y)) continue;
                x -= ma;
                y -= mb;
                sab += x * y;
                saa += x * x;
                sbb += y * y;
                pairs++;
            }
            if (pairs < 16 || saa < 1e-15 || sbb < 1e-15) continue;
            double r = sab / Math.sqrt(saa * sbb);
            if (r > best) {
                best = r;
                bestLag = k;
            }
        }
        return best == Double.NEGATIVE_INFINITY ? null : new Lag(bestLag, best);
    }

    private static double meanFinite(double[] v) {
        double s = 0;
        int c = 0;
        for (double x : v) {
            if (!Double.isFinite(x)) continue;
            s += x;
            c++;
        }
        return c == 0 ? Double.NaN : s / c;
    }
}
