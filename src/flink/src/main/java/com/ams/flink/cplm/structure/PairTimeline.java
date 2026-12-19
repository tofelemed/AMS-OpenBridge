package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.Collections;
import java.util.EnumMap;
import java.util.List;
import java.util.Map;

/**
 * CHG-264 / CHG-267 (loop types Phase 2, items 2.1 and 2.4): one cascade window on ONE time axis - the slave's
 * timestamps. Each slave sample is paired with the master's newest sample at or before it, no older than
 * {@link RoleDefaults#PARTNER_MAX_AGE_S} (an older or missing master sample = no master mode = UNKNOWN for a slave in
 * CAS). The state of every instant ({@link CascadeState}), the share of the window in each state, and the slave's
 * SP-quiet mask come from it.
 *
 * Built from the two loops' samples only, so the master's window and the slave's window build the SAME timeline: the
 * pair figures and the cause are identical on both sides (one problem per pair needs that).
 */
public final class PairTimeline {
    public final List<CplmNormalizedSample> slave;
    public final List<CplmNormalizedSample> master;
    public final long[] ts;
    public final CascadeState[] state;
    /** The aligned master sample per slave instant; null = none young enough. */
    public final CplmNormalizedSample[] masterAt;
    public final boolean[] spQuiet;
    public final Map<CascadeState, Double> shares = new EnumMap<>(CascadeState.class);
    public final double unexpectedMasterModeShare;
    /** The slave SP span the bands are a share of: the declared scale, else the observed slave SP/PV range; 0 = none. */
    public final double slaveSpan;
    /** R02 H5 (CHG-391): the raw mode values (either loop) that are no vocabulary word - distinct, at most 8. */
    public final List<String> unmappedModes = new ArrayList<>();

    private PairTimeline(List<CplmNormalizedSample> slave, List<CplmNormalizedSample> master, double declaredSpan) {
        this.slave = slave;
        this.master = master;
        int n = slave.size();
        ts = new long[n];
        state = new CascadeState[n];
        masterAt = new CplmNormalizedSample[n];
        long maxAgeMs = (long) (RoleDefaults.PARTNER_MAX_AGE_S * 1000);
        int j = -1;
        int unexpected = 0;
        for (int i = 0; i < n; i++) {
            CplmNormalizedSample s = slave.get(i);
            ts[i] = s.eventTsMs;
            while (j + 1 < master.size() && master.get(j + 1).eventTsMs <= s.eventTsMs) j++;
            CplmNormalizedSample m = j >= 0 && s.eventTsMs - master.get(j).eventTsMs <= maxAgeMs ? master.get(j) : null;
            masterAt[i] = m;
            state[i] = CascadeState.of(s.mode, m == null ? null : m.mode);
            unmapped(s.mode);
            if (m != null) unmapped(m.mode);
            if (m != null && CascadeState.unexpectedMasterMode(s.mode, m.mode)) unexpected++;
        }
        for (CascadeState c : CascadeState.values()) shares.put(c, 0.0);
        if (n > 0) for (CascadeState c : state) shares.put(c, shares.get(c) + 1.0 / n);
        unexpectedMasterModeShare = n == 0 ? 0 : (double) unexpected / n;
        slaveSpan = declaredSpan > 0 ? declaredSpan : observedSpan(slave);
        spQuiet = quietMask(slave, ts, slaveSpan);
    }

    /**
     * The timeline of one window. Both lists are filtered to [start, end), sorted by time, one sample per timestamp
     * (the first, as SignalMath.filterHalfOpen keeps).
     *
     * @param declaredSpan the slave's SP span from the structure (scale high - low); 0 or NaN = not declared
     */
    public static PairTimeline of(List<CplmNormalizedSample> slave, List<CplmNormalizedSample> master, long start, long end,
                                  double declaredSpan) {
        return new PairTimeline(window(slave, start, end), window(master, start, end),
                Double.isFinite(declaredSpan) && declaredSpan > 0 ? declaredSpan : 0);
    }

    static List<CplmNormalizedSample> window(List<CplmNormalizedSample> in, long start, long end) {
        if (in == null || in.isEmpty()) return Collections.emptyList();
        List<CplmNormalizedSample> out = new ArrayList<>(in.size());
        for (CplmNormalizedSample s : in) if (s != null && s.eventTsMs >= start && s.eventTsMs < end) out.add(s);
        out.sort((a, b) -> Long.compare(a.eventTsMs, b.eventTsMs));
        List<CplmNormalizedSample> distinct = new ArrayList<>(out.size());
        for (CplmNormalizedSample s : out) {
            if (!distinct.isEmpty() && distinct.get(distinct.size() - 1).eventTsMs == s.eventTsMs) continue;
            distinct.add(s);
        }
        return distinct;
    }

    private void unmapped(String mode) {
        if (unmappedModes.size() >= 8 || unmappedModes.contains(mode)) return;
        if (CompoundMode.MODE_NOT_IN_VOCABULARY.equals(CompoundMode.unknownReason(mode))) unmappedModes.add(mode);
    }

    public int size() {
        return ts.length;
    }

    public double share(CascadeState s) {
        Double v = shares.get(s);
        return v == null ? 0 : v;
    }

    /** The share of the window in which the role's loop is judged (SME table 2.1). */
    public double judgedShare(boolean master) {
        double sum = 0;
        for (CascadeState c : CascadeState.values()) if (c.judged(master)) sum += share(c);
        return sum;
    }

    /** The state with the largest share among those that do NOT judge the role (ties: declaration order); null = none. */
    public CascadeState dominantNotJudged(boolean master) {
        CascadeState best = null;
        for (CascadeState c : CascadeState.values()) {
            if (c.judged(master) || share(c) <= 0) continue;
            if (best == null || share(c) > share(best)) best = c;
        }
        return best;
    }

    /** The state with the largest share (ties: declaration order); UNKNOWN for an empty window. */
    public CascadeState dominant() {
        if (ts.length == 0) return CascadeState.UNKNOWN;          // CHG-273 (lab): an empty window read CLOSED
        CascadeState best = CascadeState.UNKNOWN;
        double bestShare = -1;
        for (CascadeState c : CascadeState.values()) {
            if (share(c) > bestShare) {
                best = c;
                bestShare = share(c);
            }
        }
        return best;
    }

    /** The share of slave instants whose SP is quiet. */
    public double spQuietShare() {
        if (spQuiet.length == 0) return 0;
        int q = 0;
        for (boolean b : spQuiet) if (b) q++;
        return (double) q / spQuiet.length;
    }

    /**
     * The state at an instant of either loop: the newest timeline point at or before {@code t}, no older than the
     * partner age limit; UNKNOWN when there is none (used to mask the master's own samples, item 2.4).
     */
    public CascadeState stateAt(long t) {
        int lo = 0, hi = ts.length - 1, found = -1;
        while (lo <= hi) {
            int mid = (lo + hi) >>> 1;
            if (ts[mid] <= t) {
                found = mid;
                lo = mid + 1;
            } else {
                hi = mid - 1;
            }
        }
        if (found < 0 || t - ts[found] > (long) (RoleDefaults.PARTNER_MAX_AGE_S * 1000)) return CascadeState.UNKNOWN;
        return state[found];
    }

    static double observedSpan(List<CplmNormalizedSample> slave) {
        double lo = Double.POSITIVE_INFINITY, hi = Double.NEGATIVE_INFINITY;
        for (CplmNormalizedSample s : slave) {
            for (double v : new double[]{s.sp, s.pv}) {
                if (!Double.isFinite(v)) continue;
                lo = Math.min(lo, v);
                hi = Math.max(hi, v);
            }
        }
        return hi > lo ? hi - lo : 0;
    }

    /**
     * Item 2.4: the slave SP is quiet at an instant when it stayed within {@link RoleDefaults#SP_QUIET_BAND_PCT_OF_SPAN}
     * of the span over the last {@link RoleDefaults#SP_QUIET_HOLD_S}. The first instants of the window (less history
     * than the hold) are not quiet. With no span at all (a constant SP and PV) every instant with history is quiet.
     */
    static boolean[] quietMask(List<CplmNormalizedSample> slave, long[] ts, double span) {
        int n = ts.length;
        boolean[] out = new boolean[n];
        double band = span * RoleDefaults.SP_QUIET_BAND_PCT_OF_SPAN / 100.0;
        long hold = (long) (RoleDefaults.SP_QUIET_HOLD_S * 1000);
        for (int i = 0; i < n; i++) {
            if (ts[i] - ts[0] < hold) continue;
            double lo = slave.get(i).sp, hi = lo;
            for (int k = i - 1; k >= 0 && ts[i] - ts[k] <= hold; k--) {
                lo = Math.min(lo, slave.get(k).sp);
                hi = Math.max(hi, slave.get(k).sp);
            }
            out[i] = hi - lo <= band;
        }
        return out;
    }
}
