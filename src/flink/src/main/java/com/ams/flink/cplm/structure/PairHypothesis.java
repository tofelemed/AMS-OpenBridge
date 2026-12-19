package com.ams.flink.cplm.structure;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

/**
 * R02 M3 (CHG-396, SME review R02 section 1 item 6, section 6, T38): one candidate explanation of a cascade pair's problem,
 * with the evidence for it and against it. The cause rules no longer stop at the first rule that fits: every hypothesis
 * the eligible evidence raises is listed ({@link PairAssessment#hypotheses}); the pair keeps a primary cause only when a
 * hypothesis is {@link #SUPPORTED}, otherwise it is unresolved ({@link PairAssessment#unresolved}).
 *
 * A Flink POJO (public no-arg constructor, public fields, arrays - never Kryo), carried on the pair record.
 */
public class PairHypothesis implements Serializable {
    private static final long serialVersionUID = 1L;

    /** Eligible evidence supports it enough to name it as the cause. */
    public static final String SUPPORTED = "SUPPORTED";
    /** Possible: some evidence points to it, not enough to name it (an observation, a shape feature, a provisional ratio). */
    public static final String CANDIDATE = "CANDIDATE";

    /** SLAVE_VALVE, SLAVE_CYCLES, SUPPLY_OR_CAPACITY, UPSTREAM_DEMAND, SLAVE_TUNING, TOO_CLOSE_IN_SPEED, MASTER_TUNING, SHARED_DISTURBANCE. */
    public String cause;
    /** The loop the hypothesis sits on; null for the pair as a whole. */
    public String loopId;
    /** {@link #SUPPORTED} or {@link #CANDIDATE}. */
    public String status;
    /** Evidence codes for it (e.g. VP_NOT_FOLLOWING, STICTION_QUALIFIED_SHAPE, VALVE_SHAPE_ONLY). */
    public String[] supporting = new String[0];
    /** Evidence codes against it, or the limits of its evidence (e.g. PROVISIONAL_SPEED_EVIDENCE). */
    public String[] contradicting = new String[0];

    public PairHypothesis() {
    }

    static PairHypothesis of(String cause, String loopId, String status, String[] supporting, String... contradicting) {
        PairHypothesis h = new PairHypothesis();
        h.cause = cause;
        h.loopId = loopId;
        h.status = status;
        h.supporting = supporting == null ? new String[0] : supporting;
        h.contradicting = contradicting == null ? new String[0] : contradicting;
        return h;
    }

    public boolean supported() {
        return SUPPORTED.equals(status);
    }

    /** The first hypothesis with this cause, or null. */
    static PairHypothesis find(List<PairHypothesis> hs, String cause) {
        for (PairHypothesis h : hs) if (cause.equals(h.cause)) return h;
        return null;
    }

    /** Adds a hypothesis, or the extra evidence to the one already listed for the cause (a SUPPORTED status wins). */
    static void add(List<PairHypothesis> hs, PairHypothesis h) {
        PairHypothesis at = find(hs, h.cause);
        if (at == null) {
            hs.add(h);
            return;
        }
        if (h.supported()) at.status = SUPPORTED;
        at.supporting = merge(at.supporting, h.supporting);
        at.contradicting = merge(at.contradicting, h.contradicting);
    }

    private static String[] merge(String[] a, String[] b) {
        List<String> out = new ArrayList<>(Arrays.asList(a));
        for (String s : b) if (!out.contains(s)) out.add(s);
        return out.toArray(new String[0]);
    }
}
