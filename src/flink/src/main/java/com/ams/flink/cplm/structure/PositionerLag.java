package com.ams.flink.cplm.structure;

/**
 * R02 L3 (CHG-398, SME review R02 section 7, T10): a positioner follows its command with a lag, so a valve position that
 * differs from the command at the same instant but matches what the command was a moment earlier is not a mismatch. The
 * position at instant i matches when it is within the tolerance of the command at ANY instant of
 * [t_i - lag, t_i] (the command it may still be travelling to); only a position that matches none of them is off.
 *
 * <p>A helper only: the cascade pair's valve-position check ({@code PairMeasures.vp}) and its split-range branch command
 * belong to workstream B (R02 H3), which wires this in. {@link #DEFAULT_LAG_S} is the pending default until the plant
 * declares the positioner's dynamics (D13); a lag of 0 is the same-instant comparison used before R02.
 */
public final class PositionerLag {
    /** Pending default positioner allowance (s) until the plant declares it (D13). */
    public static final double DEFAULT_LAG_S = 10.0;

    private PositionerLag() {
    }

    /**
     * True when the position at {@code i} is more than {@code tolPp} from the command at every instant of
     * [ts[i] - lagS, ts[i]]. Position and command in % of range; NaN position or command instants are skipped (no command
     * in reach: false, nothing to compare).
     */
    public static boolean mismatch(long[] tsMs, double[] positionPct, double[] commandPct, int i, double lagS, double tolPp) {
        double v = positionPct[i];
        if (!Double.isFinite(v)) return false;
        long from = tsMs[i] - (long) (Math.max(0, lagS) * 1000.0);
        boolean seen = false;
        for (int k = i; k >= 0 && tsMs[k] >= from; k--) {
            double c = commandPct[k];
            if (!Double.isFinite(c)) continue;
            seen = true;
            if (Math.abs(v - c) <= tolPp) return false;
        }
        return seen;
    }
}
