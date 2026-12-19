package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.function.IntPredicate;

/**
 * R02 H9 (CHG-397, SME review R02 section 15.1, T33): which instants of a cascade window may feed the pair-dynamics checks.
 * An instant is ELIGIBLE when the cascade is CLOSED and both inputs are valid there (the slave sample and the aligned master
 * sample of good quality). Eligible instants form homogeneous SEGMENTS - a run breaks at any other state, an invalid input or
 * a time gap longer than {@link RoleDefaults#PARTNER_MAX_AGE_S} - and the cycle period, lag, master swing and slave shape
 * checks read ONE segment (the longest), never separate pieces glued into one waveform. Per-instant checks (link, limit
 * time) keep every closed instant, so transition samples stay available for transfer / chatter checks.
 *
 * Durations: an instant holds until the next one, at most the gap limit (the rest is DATA_GAP); the last instant holds the
 * window's median step. The excluded time is reported by reason: STATE_&lt;state&gt;, SLAVE_INPUT_INVALID,
 * MASTER_INPUT_INVALID, DATA_GAP.
 */
public final class PairEligibility {
    public static final String SLAVE_INPUT_INVALID = "SLAVE_INPUT_INVALID";
    public static final String MASTER_INPUT_INVALID = "MASTER_INPUT_INVALID";
    public static final String DATA_GAP = "DATA_GAP";

    public final boolean[] eligible;
    /** The eligible segments, [from, to) in timeline indices, in time order. */
    public final List<int[]> segments;
    /** The longest eligible segment (by duration; ties: the earliest); null when there is none. */
    public final int[] longest;
    public final double eligibleS, longestS;
    /** The excluded seconds by reason, in first-seen order. */
    public final Map<String, Double> excludedS;

    private final PairTimeline t;
    private final long[] holdMs;

    private PairEligibility(PairTimeline t) {
        this.t = t;
        int n = t.size();
        long gap = (long) (RoleDefaults.PARTNER_MAX_AGE_S * 1000);
        holdMs = new long[n];
        long median = medianStep(t.ts);
        excludedS = new LinkedHashMap<>();
        eligible = new boolean[n];
        double el = 0;
        for (int i = 0; i < n; i++) {
            long step = i + 1 < n ? t.ts[i + 1] - t.ts[i] : median;
            holdMs[i] = Math.min(step, gap);
            if (step > gap) add(DATA_GAP, step - gap);
            String why = reason(t, i);
            eligible[i] = why == null;
            if (why == null) el += holdMs[i]; else add(why, holdMs[i]);
        }
        eligibleS = el / 1000.0;
        segments = runs(i -> eligible[i]);
        int[] best = null;
        double bestS = 0;
        for (int[] s : segments) {
            double d = durationS(s);
            if (best == null || d > bestS) {
                best = s;
                bestS = d;
            }
        }
        longest = best;
        longestS = best == null ? 0 : bestS;
    }

    public static PairEligibility of(PairTimeline t) {
        return new PairEligibility(t);
    }

    /** Why instant i is not eligible; null when it is. */
    static String reason(PairTimeline t, int i) {
        if (t.state[i] != CascadeState.CLOSED) return "STATE_" + t.state[i].name();
        if (!t.slave.get(i).isGoodQuality()) return SLAVE_INPUT_INVALID;
        CplmNormalizedSample m = t.masterAt[i];
        if (m == null || !m.isGoodQuality()) return MASTER_INPUT_INVALID;
        return null;
    }

    /** The runs of instants matching {@code in}, split at a time gap longer than the partner age limit. */
    public List<int[]> runs(IntPredicate in) {
        long gap = (long) (RoleDefaults.PARTNER_MAX_AGE_S * 1000);
        List<int[]> out = new ArrayList<>();
        int from = -1;
        for (int i = 0; i <= t.size(); i++) {
            boolean keep = i < t.size() && in.test(i) && (from < 0 || t.ts[i] - t.ts[i - 1] <= gap);
            if (from >= 0 && !keep) {
                out.add(new int[]{from, i});
                from = -1;
            }
            if (i < t.size() && in.test(i) && from < 0) from = i;
        }
        return out;
    }

    /** The longest run (by sample count; ties: the earliest) matching {@code in}; null when none. */
    public int[] longestRun(IntPredicate in) {
        int[] best = null;
        for (int[] r : runs(in)) if (best == null || r[1] - r[0] > best[1] - best[0]) best = r;
        return best;
    }

    /** True when the run is the whole timeline (the checks then read exactly what they read before R02). */
    public boolean whole(int[] run) {
        return run != null && run[0] == 0 && run[1] == t.size();
    }

    public double durationS(int[] run) {
        long ms = 0;
        for (int i = run[0]; i < run[1]; i++) ms += holdMs[i];
        return ms / 1000.0;
    }

    /** The master samples whose time falls inside the run (the master's own cadence, not the slave-aligned copies). */
    public List<CplmNormalizedSample> masterWithin(int[] run) {
        if (whole(run)) return t.master;
        long from = t.ts[run[0]], to = t.ts[run[1] - 1];
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (CplmNormalizedSample m : t.master) if (m.eventTsMs >= from && m.eventTsMs <= to) out.add(m);
        return out;
    }

    /** Fills the H9 fields of the pair record. */
    void fill(PairAssessment a) {
        a.eligibleDurationS = eligibleS;
        a.eligibleSegments = segments.size();
        a.dynamicsSegmentS = longest == null ? Double.NaN : longestS;
        a.excludedReasons = excludedS.keySet().toArray(new String[0]);
        a.excludedDurationsS = new double[a.excludedReasons.length];
        for (int k = 0; k < a.excludedReasons.length; k++) a.excludedDurationsS[k] = excludedS.get(a.excludedReasons[k]);
    }

    private void add(String why, long ms) {
        excludedS.merge(why, ms / 1000.0, Double::sum);
    }

    static long medianStep(long[] ts) {
        if (ts.length < 2) return 0;
        long[] d = new long[ts.length - 1];
        for (int i = 1; i < ts.length; i++) d[i - 1] = ts[i] - ts[i - 1];
        Arrays.sort(d);
        return d[d.length / 2];
    }
}
