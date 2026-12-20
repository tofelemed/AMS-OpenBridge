package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;

/**
 * CHG-441 (lab 20 Dec, scenario cascade-sp-steps): set-point moves are servo moves, not oscillation. The master's set point
 * stepped every 8 minutes; both PVs followed the steps, the cycle check read the square wave as a cycle of both loops with
 * the same period and the cause read MASTER_TUNING_OR_DISTURBANCE.
 *
 * <p>The cascade's cycle checks (each loop's cycle period, who leads, the master's output swing period) therefore read the
 * longest stretch of the dynamics segment ({@link PairEligibility#longest}) in which the MASTER set point is steady - the
 * pair's existing set-point rule ({@link PairTimeline#quietMask}, the slave's quiet SP for "slave cycles alone"): the master
 * SP stayed within {@link RoleDefaults#SP_QUIET_BAND_PCT_OF_SPAN} of the master's span over the last
 * {@link RoleDefaults#SP_QUIET_HOLD_S}. Unlike the slave's mask, instants with less history than the hold count as steady
 * when no move is seen, so a window whose master set point never moves reads exactly the segment it read before (a real
 * oscillation on a constant set point is still found, with the same figures). The slave's set point is not used: in a closed
 * cascade it is the master's output and moves all the time.
 */
public final class MasterSpSteady {

    private MasterSpSteady() {
    }

    /**
     * The run the cycle checks read: the longest run of {@code el.longest} with the master set point steady (ties: the
     * earliest); the segment itself when the set point is steady throughout; null when there is no segment or no steady
     * instant in it.
     */
    public static int[] cycleRun(PairTimeline t, PairEligibility el) {
        int[] seg = el.longest;
        if (seg == null) return null;
        boolean[] steady = mask(t);
        int[] best = null;
        int from = -1;
        for (int i = seg[0]; i <= seg[1]; i++) {
            boolean in = i < seg[1] && steady[i];
            if (in && from < 0) from = i;
            if (!in && from >= 0) {
                if (best == null || i - from > best[1] - best[0]) best = new int[]{from, i};
                from = -1;
            }
        }
        return best != null && best[0] == seg[0] && best[1] == seg[1] ? seg : best;
    }

    /** Per timeline instant: no master set-point move beyond the band within the hold before it (an instant with no master sample: steady). */
    static boolean[] mask(PairTimeline t) {
        int n = t.size();
        boolean[] out = new boolean[n];
        double band = span(t) * RoleDefaults.SP_QUIET_BAND_PCT_OF_SPAN / 100.0;
        long hold = (long) (RoleDefaults.SP_QUIET_HOLD_S * 1000);
        for (int i = 0; i < n; i++) {
            double sp = sp(t.masterAt[i]);
            boolean steady = true;
            for (int k = i - 1; steady && Double.isFinite(sp) && k >= 0 && t.ts[i] - t.ts[k] <= hold; k--) {
                double before = sp(t.masterAt[k]);
                steady = !Double.isFinite(before) || Math.abs(sp - before) <= band;
            }
            out[i] = steady;
        }
        return out;
    }

    /** The master's observed SP and PV range over the window (its declared range is not on the pair's scales); 0 = none. */
    static double span(PairTimeline t) {
        double lo = Double.POSITIVE_INFINITY, hi = Double.NEGATIVE_INFINITY;
        for (CplmNormalizedSample m : t.master) {
            for (double v : new double[]{m.sp, m.pv}) {
                if (!Double.isFinite(v)) continue;
                lo = Math.min(lo, v);
                hi = Math.max(hi, v);
            }
        }
        return hi > lo ? hi - lo : 0;
    }

    private static double sp(CplmNormalizedSample m) {
        return m == null ? Double.NaN : m.sp;
    }
}
