package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.response.G12Result;
import com.ams.flink.cplm.response.model.Quantity;

import java.io.Serializable;

/**
 * CHG-292 (loop types Phase 3, item 3.4): one cascade member's model, as the pair stage needs it to compare the two loops'
 * speeds - taken from a System Response result that produced a model (CANDIDATE or VALIDATED). Side output of the response
 * operator, keyed by structure id into {@link PairResponseFunction}, where the newest of each role is keyed state.
 *
 * A Flink POJO (public no-arg constructor, public fields; numbers NaN when the result had none).
 */
public class PairModelNote implements Serializable {
    private static final long serialVersionUID = 1L;

    public String structureId, role, loopId, partnerLoopId;
    public String eventId, methodRunId, modelState, family;
    /** CHG-446: the result's input path - which kind of model this is (the slave: OP_TO_PV / VP_TO_PV; the master: SLAVE_SP_TO_PV). */
    public String pathId;
    public double deadTimeS = Double.NaN, timeConstantS = Double.NaN, t63S = Double.NaN, sampleGridS = Double.NaN;
    public boolean integrating;
    /**
     * CHG-446: the event gave no model because its response is faster than its samples (subgate D reason
     * {@value #FASTER_THAN_SAMPLES}, CHG-445): the loop is known to be fast, only not how fast - the pair reports a lower bound.
     */
    public boolean fasterThanSamples;
    /** CHG-446: the estimator's no-model reason (CHG-445) for a response faster than the event's samples. */
    public static final String FASTER_THAN_SAMPLES = "RESPONSE_FASTER_THAN_SAMPLES";
    public long t0Ms, tEndMs;

    public PairModelNote() {
    }

    /**
     * The note of a stamped result with a model; null when the result has none (no model, rejected, censored) - except, CHG-446,
     * an uncensored result whose fit found the response faster than its samples ({@link #fasterThanSamples}, no parameters).
     */
    public static PairModelNote of(G12Result g, String structureId, String role, String partnerLoopId) {
        if (g == null || structureId == null || role == null) return null;
        boolean fast = fasterThanSamples(g);
        if (!fast && !"CANDIDATE".equals(g.modelState) && !"VALIDATED".equals(g.modelState)) return null;
        PairModelNote n = new PairModelNote();
        n.structureId = structureId;
        n.role = role;
        n.loopId = g.loopId;
        n.partnerLoopId = partnerLoopId;
        n.eventId = g.eventId;
        n.methodRunId = g.methodRunId;
        n.modelState = g.modelState;
        n.pathId = g.pathId;
        n.t0Ms = g.windowStartMs;
        n.tEndMs = g.windowEndMs;
        n.deadTimeS = value(g, "dead_time");
        double tau = value(g, "time_constant");
        double tau1 = value(g, "time_constant_1"), tau2 = value(g, "time_constant_2");
        boolean second = Double.isFinite(tau1) || Double.isFinite(tau2);
        n.timeConstantS = second ? zero(tau1) + zero(tau2) : tau;
        n.integrating = Double.isFinite(value(g, "integrating_gain"));
        n.t63S = value(g, "t63");
        n.fasterThanSamples = fast;
        Object grid = g.subgates.containsKey("A") ? g.subgates.get("A").outputs.get("sample_grid_s") : null;
        n.sampleGridS = grid instanceof Number ? ((Number) grid).doubleValue() : Double.NaN;
        // the family as cplm-api names the stored model (ResponseResultStore: the identified parameters decide)
        n.family = Double.isFinite(value(g, "damping_ratio")) ? "SO_UNDERDAMPED" : second ? "SOPDT"
                : n.integrating ? (Double.isFinite(tau) ? "INTEGRATOR_LAG" : "IPDT") : "FOPDT";
        return n;
    }

    /** CHG-446: no model, not censored, and subgate D names a response faster than the samples. */
    static boolean fasterThanSamples(G12Result g) {
        if ("CANDIDATE".equals(g.modelState) || "VALIDATED".equals(g.modelState) || "CENSORED".equals(g.evaluationState)) return false;
        G12Result.Subgate d = g.subgates.get("D");
        return d != null && FASTER_THAN_SAMPLES.equals(d.outputs.get("reason"));
    }

    static double value(G12Result g, String id) {
        Quantity q = g.metrics.get(id);
        return q == null || !q.available() ? Double.NaN : q.value;
    }

    private static double zero(double v) {
        return Double.isFinite(v) ? v : 0;
    }

    public boolean validated() {
        return "VALIDATED".equals(modelState);
    }
}
