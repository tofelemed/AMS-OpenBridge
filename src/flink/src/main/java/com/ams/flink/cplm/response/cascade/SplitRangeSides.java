package com.ams.flink.cplm.response.cascade;

/**
 * CHG-295 (loop types Phase 3, item 3.5 - structure only): split range, "one model per side". One controller output drives
 * valve A below the split point and valve B above it, with a different process gain on each side (SME note 2.2), so a
 * System Response event is modelled for one side only: the side the applied input stayed on for the whole event. An event
 * whose input crossed the split point (beyond the dead band) belongs to neither side and is not modelled (censor
 * {@link #CENSOR_CROSSED}). The validation holdout is kept per side ({@link #holdoutKey}), never across sides.
 *
 * Not wired in this release: a split-range structure can be saved only once its member signals (valve B position, split
 * points) are mapped (Phase 5), and the engine applies only cascade rows ({@code RoleApplicability.engineApplies}). Phase 5
 * calls {@link #eventSide} at the close of a split-range loop's event with the split point from the membership.
 */
public final class SplitRangeSides {
    public static final String CENSOR_CROSSED = "SPLIT_POINT_CROSSED";
    /** R02 section 10 (CHG-404, E08): an event with the output in overlap (both valves open) is its own regime. */
    public static final String CENSOR_OVERLAP = "SPLIT_OVERLAP";
    /** R02 (CHG-404): one model per side needs two valves; a split with more is not modelled per valve. */
    public static final String CENSOR_MORE_VALVES = "SPLIT_MORE_THAN_TWO_VALVES";

    public enum Side { A, B, AT_SPLIT, CROSSED, OVERLAP }

    private SplitRangeSides() {
    }

    /** The side of one output value (% of the output range) against the split point, with a dead band either side. */
    public static Side sideOf(double op, double splitPct, double deadBandPct) {
        if (!Double.isFinite(op)) return Side.AT_SPLIT;
        if (op < splitPct - deadBandPct) return Side.A;
        if (op > splitPct + deadBandPct) return Side.B;
        return Side.AT_SPLIT;
    }

    /**
     * The side of a whole event from its applied input over the capture: A or B when every value lies on that side or in the
     * dead band (at least one value clearly on the side), CROSSED when values lie clearly on both sides, AT_SPLIT when every
     * value sits in the dead band (no side to model).
     */
    public static Side eventSide(double[] u, double splitPct, double deadBandPct) {
        boolean a = false, b = false;
        if (u != null) {
            for (double v : u) {
                Side s = sideOf(v, splitPct, deadBandPct);
                if (s == Side.A) a = true;
                if (s == Side.B) b = true;
            }
        }
        if (a && b) return Side.CROSSED;
        return a ? Side.A : b ? Side.B : Side.AT_SPLIT;
    }

    /** The holdout an event of this side is validated against (one per side; a standalone loop keeps its single holdout). */
    public static String holdoutKey(Side side) {
        return side == Side.A || side == Side.B ? "SIDE_" + side.name() : null;
    }
}
