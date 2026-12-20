package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.ResponseCapture;
import com.ams.flink.cplm.response.ResponseJobConfig;
import com.ams.flink.cplm.response.metrics.EventDataset;
import com.ams.flink.cplm.structure.CompoundMode;
import com.ams.flink.cplm.structure.MemberSignals;
import com.ams.flink.cplm.structure.SplitRangeRules;
import com.ams.flink.cplm.structure.TypeDefaults;

/**
 * CHG-365 (loop types Phase 5, item 5.6): which samples of a ratio / split range / override / feedforward loop a System
 * Response event is captured on, against which input, and which closed events are not modelled (SME note table 2.3
 * "Response to SP changes": ratio = inner model, split range = one model per side, override = only while selected,
 * feedforward = the feedforward as an input). Every signal is the loop's OWN (member signals on its sample), so the live job
 * and the bounded replay decide alike.
 *
 * <ul>
 *   <li><b>Ratio slave (inner model):</b> as a cascade slave - captured in the job's capture modes and in CAS / RCAS (its
 *       normal mode: the set point comes from the ratio block); a set-point step in CAS / RCAS is a remote-reference step
 *       (CASCADE_SP_STEP, the closed-loop method of a servo step); CHG-442: a further move while it is open makes it a
 *       routine-identification window, as for a cascade slave. Its own output (VP when usable) is the input.</li>
 *   <li><b>Split-range controller:</b> with both valves' split points the input is the controller output on both sides (the
 *       loop's VP is valve A's only), captured as today; at the close the event's side is judged from its applied input
 *       ({@link #eventSide}): CROSSED is censored SPLIT_POINT_CROSSED, AT_SPLIT (no value clearly on a side) is censored
 *       AT_SPLIT_POINT, A or B is modelled against that side's own holdout. Without split points: the standalone rule.</li>
 *   <li><b>Override candidate:</b> captured only while selected ({@code sel} >= 0.5); an event open when the loop stops being
 *       selected is censored NOT_SELECTED. A sample without a usable flag is taken as today.</li>
 *   <li><b>Feedforward controlled loop:</b> captured as today; an event during which the feedforward part ({@code ff}, 0 while
 *       {@code ff_on} < 0.5) moved more than {@link TypeDefaults#FF_QUIET_BAND_PCT} pp peak to peak is censored
 *       FEEDFORWARD_MOVED - a two-input response the single-input estimators cannot separate. No ff: as today.</li>
 * </ul>
 */
public final class TypeResponseRules {
    public static final String CENSOR_NOT_SELECTED = "NOT_SELECTED";
    public static final String CENSOR_AT_SPLIT = "AT_SPLIT_POINT";
    public static final String REASON_SPLIT_POINTS_MISSING = "SPLIT_POINTS_MISSING";
    public static final String REASON_SELECTED_MISSING = "SELECTED_SIGNAL_MISSING";
    public static final String REASON_FF_MISSING = "FEEDFORWARD_SIGNAL_MISSING";

    private TypeResponseRules() {
    }

    /** How the sample enters the capture; null = the standalone rule, exactly as today. */
    public static RoleInput input(TypeRole r, CplmNormalizedSample s, ResponseJobConfig cfg) {
        if (r.ratio()) {
            boolean remote = remote(s.mode);
            return new RoleInput(remote || cfg.capturesIn(s.mode), false, remote, false, null);
        }
        if (r.split()) return r.splitPoints ? new RoleInput(cfg.capturesIn(s.mode), true, false, false, null) : null;
        if (r.override()) {
            Double sel = selectedFlag(s);
            if (sel == null) return null;
            boolean selected = selected(sel);
            return new RoleInput(selected && cfg.capturesIn(s.mode), false, false, false, null, !selected);
        }
        return null;
    }

    /** CAS / RCAS: the set point comes from outside the loop (the ratio block). */
    static boolean remote(String mode) {
        CompoundMode.Word w = CompoundMode.actual(mode);
        return w == CompoundMode.Word.CAS || w == CompoundMode.Word.RCAS;
    }

    /** The override selected flag on the sample (GOOD, fresh), or null. */
    static Double selectedFlag(CplmNormalizedSample s) {
        return MemberSignals.value(s, MemberSignals.SEL);
    }

    static boolean selected(double sel) {
        return sel >= TypeDefaults.SELECTED_THRESHOLD;
    }

    /** The feedforward part on the sample, % of output (0 while switched off); NaN when it is not usable. */
    static double feedforwardPart(CplmNormalizedSample s) {
        Double ff = MemberSignals.value(s, MemberSignals.FF);
        if (ff == null) return Double.NaN;
        Double on = MemberSignals.value(s, MemberSignals.FF_ON);
        return on != null && !selected(on) ? 0.0 : ff;
    }

    /**
     * The side of a split-range event from its applied input over the capture (the valid samples of its dataset, pre-support
     * included): every value is placed by {@link SplitRangeRules#side} (the membership's split points and dead band, either
     * valve direction); values clearly on both sides = CROSSED, on one side only = that side, on none = AT_SPLIT. R02 (CHG-404,
     * E08): any value in OVERLAP (both valves open) makes the event OVERLAP - not modelled with a one-valve model.
     */
    static SplitRangeSides.Side eventSide(TypeRole r, EventDataset d) {
        boolean a = false, b = false, overlap = false;
        for (int i = 0; i < d.size(); i++) {
            if (!d.valid[i]) continue;
            String side = SplitRangeRules.side(r.membership, d.u[i]);
            if ("A".equals(side)) a = true;
            if ("B".equals(side)) b = true;
            if ("OVERLAP".equals(SplitRangeRules.regime(r.membership, d.u[i]))) overlap = true;
        }
        if (a && b) return SplitRangeSides.Side.CROSSED;
        if (overlap) return SplitRangeSides.Side.OVERLAP;
        return a ? SplitRangeSides.Side.A : b ? SplitRangeSides.Side.B : SplitRangeSides.Side.AT_SPLIT;
    }

    /** True when the feedforward part moved more than its quiet band (pp of output) between {@code lo} and {@code hi}. */
    static boolean feedforwardMoved(double lo, double hi) {
        return Double.isFinite(lo) && Double.isFinite(hi) && FeedforwardInput.moved(new double[] {lo, hi}, TypeDefaults.FF_QUIET_BAND_PCT);
    }

    /**
     * A closed event the capture completed but the type rule does not model: censored with {@code reason} before it is
     * evaluated (the evaluator then neither fits it nor holds it as the next holdout). An event the capture already censored or
     * rejected keeps its own reason.
     */
    static boolean censorCompleted(ResponseCapture.Closed c, String reason) {
        if (!"COMPLETE".equals(c.event.captureState)) return false;
        c.event.captureState = "CENSORED";
        c.event.censorReason = reason;
        return true;
    }
}
