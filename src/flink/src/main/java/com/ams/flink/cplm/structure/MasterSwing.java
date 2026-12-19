package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.engine.SignalMath;

import java.util.ArrayDeque;
import java.util.Deque;
import java.util.List;

/**
 * CHG-275 (loop types, lab finding of the Phase 2 run on 18 Dec 2026): a badly tuned master that swings its output drives
 * the slave into its limits; cause rule 5 ("slave limited") then fired before rule 7 ("master tuning") and named the
 * wrong loop. Owner rule: limit time counts as "slave limited" only while the master is NOT swinging; limit episodes that
 * coincide with the master's swing count toward master tuning.
 *
 * <p>The master swings at a closed slave instant when
 * <ol>
 *   <li>its output cycles over the window: the master output (= the slave set point) has a valid oscillation period -
 *       an ACF period inside the SLAVE's class period band with the slave profile's regularity floor
 *       ({@link PairSignals#cyclePeriodS}). The slave's band, because the master output is the slave's set point: a swing
 *       the slave has to chase is one on its time scale (the lab master cycled at 80 s, below a TIC band, and still
 *       drove the flow slave to its limits); stored as {@link PairAssessment#masterSwingPeriodS}; and</li>
 *   <li>its output moves by at least {@link RoleDefaults#MASTER_SWING_MIN_PP} peak to peak, in % of the master output
 *       range, over one such cycle centred on the instant.</li>
 * </ol>
 * A slave pinned at a limit by its own capacity (supply lost) sees the master's output wind up and stay at an end: no
 * swing there, so that limit time stays the slave's. A master output with no valid cycle never swings, so a window whose
 * master output does not cycle keeps the Phase 2 figures exactly.
 */
public final class MasterSwing {

    private MasterSwing() {
    }

    /**
     * Per slave instant: closed and the master swings there. All false when the master output does not cycle. R02 H9
     * (CHG-397): the swing period is read on {@code periodSamples} - the master samples of the one eligible segment (all of
     * them when the window is all eligible) - never on separate pieces glued together; the peak-to-peak stays per instant.
     */
    public static boolean[] swinging(PairAssessment a, PairTimeline t, PairMeasures.Scale sc, List<Integer> closed,
                                     CplmLoopDynamicsProfile slaveProfile, List<CplmNormalizedSample> periodSamples) {
        boolean[] out = new boolean[t.size()];
        if (t.master.isEmpty() || closed.isEmpty() || periodSamples.isEmpty()) return out;
        double[] pop = new double[periodSamples.size()];
        for (int k = 0; k < pop.length; k++) pop[k] = PairMeasures.pct(periodSamples.get(k).op, sc.masterOpLow, sc.masterOpHigh);
        double period = PairSignals.cyclePeriodS(pop, SignalMath.inferSamplePeriodSec(periodSamples), slaveProfile);
        a.masterSwingPeriodS = period;
        if (!(period > 0) || !Double.isFinite(period)) return out;
        double[] op = new double[t.master.size()];
        for (int k = 0; k < op.length; k++) op[k] = PairMeasures.pct(t.master.get(k).op, sc.masterOpLow, sc.masterOpHigh);
        double[] ptp = peakToPeak(t.master, op, t.ts, (long) (period * 500.0));   // half a cycle each side, ms
        for (int i : closed) out[i] = ptp[i] >= RoleDefaults.MASTER_SWING_MIN_PP;
        return out;
    }

    /**
     * For each instant {@code at[i]} (ascending): the master output's peak-to-peak (pp of its range) over
     * [at - half, at + half]; 0 with no finite value. Sliding max / min, linear in the two lists.
     */
    static double[] peakToPeak(List<CplmNormalizedSample> master, double[] v, long[] at, long half) {
        int n = master.size();
        double[] out = new double[at.length];
        Deque<Integer> max = new ArrayDeque<>(), min = new ArrayDeque<>();
        int hi = 0;                                                   // next master index to take in
        for (int i = 0; i < at.length; i++) {
            long from = at[i] - half, to = at[i] + half;
            for (; hi < n && master.get(hi).eventTsMs <= to; hi++) {
                if (!Double.isFinite(v[hi])) continue;
                while (!max.isEmpty() && v[max.peekLast()] <= v[hi]) max.pollLast();
                max.addLast(hi);
                while (!min.isEmpty() && v[min.peekLast()] >= v[hi]) min.pollLast();
                min.addLast(hi);
            }
            while (!max.isEmpty() && master.get(max.peekFirst()).eventTsMs < from) max.pollFirst();
            while (!min.isEmpty() && master.get(min.peekFirst()).eventTsMs < from) min.pollFirst();
            out[i] = max.isEmpty() ? 0 : v[max.peekFirst()] - v[min.peekFirst()];
        }
        return out;
    }
}
