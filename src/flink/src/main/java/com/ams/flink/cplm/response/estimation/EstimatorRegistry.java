package com.ams.flink.cplm.response.estimation;

import com.ams.flink.cplm.response.event.EventType;
import com.ams.flink.cplm.response.event.InputPathResolver;
import com.ams.flink.cplm.response.model.ModelFamily;

/** Legality table family x path x estimator (spec §2.7): unsupported combinations are named, never replaced. */
public final class EstimatorRegistry {
    private EstimatorRegistry() {}

    public static String legality(InputPathResolver.Path path, EventType type, ModelFamily family) {
        if (!family.supported()) return "UNSUPPORTED_MODEL_FAMILY";
        if (path == InputPathResolver.Path.SLAVE_SP_TO_PV) return "CASCADE_MASTER_OP_IS_NOT_AN_APPLIED_INPUT";
        if (type == EventType.ROUTINE_IDENTIFICATION || type == EventType.SERVO_STEP || type == EventType.CASCADE_SP_STEP) {
            // CHG-216: integrating loops use the closed-loop method on the PV's rate of change
            return family.integrating() ? "PEM_RATE_FOR_INTEGRATING" : "PEM_REQUIRED_FOR_CLOSED_LOOP";
        }
        return "OK";
    }

    /**
     * CHG-290 (loop types Phase 3): the legality when the applied input's availability is known. A SLAVE_SP_TO_PV path with
     * its input available (a cascade master while closed: its OP is the slave's set point) is modelled as an OP path; every
     * other path exactly as {@link #legality(InputPathResolver.Path, EventType, ModelFamily)}.
     */
    public static String legality(InputPathResolver.Path path, EventType type, ModelFamily family, boolean uAppliedAvailable) {
        if (masterInputTest(path, type, family, uAppliedAvailable)) return MASTER_OP_IS_FEEDBACK;
        return legality(asApplied(path, uAppliedAvailable), type, family);
    }

    public static ModelEstimator forPath(InputPathResolver.Path path, EventType type, ModelFamily family, boolean uAppliedAvailable) {
        if (masterInputTest(path, type, family, uAppliedAvailable)) return null;
        return forPath(asApplied(path, uAppliedAvailable), type, family);
    }

    /**
     * CHG-443: the legality when it is also known whether the event's input moved under the loop's own controller
     * ({@code feedbackInput}: captured in a closed-loop mode, the rollback switch off). The master rule generalised to every
     * loop: in closed loop the OP is feedback, so an INPUT_TEST there is no open-loop experiment - not legal
     * ({@link #OP_IS_FEEDBACK}) on an OP or VP path; an approved exogenous test record (path EXOGENOUS_TEST) and a master's path
     * (its own CHG-440 rules) are unchanged. Set-point events keep the closed-loop method. {@code feedbackInput} false = exactly
     * {@link #legality(InputPathResolver.Path, EventType, ModelFamily, boolean)}.
     */
    public static String legality(InputPathResolver.Path path, EventType type, ModelFamily family, boolean uAppliedAvailable,
                                  boolean feedbackInput) {
        if (feedbackInputTest(path, type, family, uAppliedAvailable, feedbackInput)) return OP_IS_FEEDBACK;
        return legality(path, type, family, uAppliedAvailable);
    }

    public static ModelEstimator forPath(InputPathResolver.Path path, EventType type, ModelFamily family, boolean uAppliedAvailable,
                                         boolean feedbackInput) {
        if (feedbackInputTest(path, type, family, uAppliedAvailable, feedbackInput)) return null;
        return forPath(path, type, family, uAppliedAvailable);
    }

    /** CHG-443: the legality of an input test whose input was the loop's own closed-loop output (any loop but a closed master). */
    public static final String OP_IS_FEEDBACK = "OP_IS_FEEDBACK_WHILE_CLOSED";

    private static boolean feedbackInputTest(InputPathResolver.Path path, EventType type, ModelFamily family, boolean uAppliedAvailable,
                                             boolean feedbackInput) {
        return feedbackInput && type == EventType.INPUT_TEST && family.supported()
                && (path == InputPathResolver.Path.OP_TO_PV || path == InputPathResolver.Path.VP_TO_PV);   // a master keeps its own rules
    }

    /**
     * CHG-440: the legality of an input test on a closed cascade master. Closed means the master is in automatic, so its OP
     * moves are its controller's feedback - never an exogenous excitation - and an open-loop fit of them is no outer model
     * (lab 20 Dec: tau pinned at 7200 s). Its outer model comes from its set-point steps (the closed-loop method).
     */
    public static final String MASTER_OP_IS_FEEDBACK = "CASCADE_MASTER_OP_IS_FEEDBACK_WHILE_CLOSED";

    private static boolean masterInputTest(InputPathResolver.Path path, EventType type, ModelFamily family, boolean uAppliedAvailable) {
        return path == InputPathResolver.Path.SLAVE_SP_TO_PV && uAppliedAvailable && type == EventType.INPUT_TEST && family.supported();
    }

    private static InputPathResolver.Path asApplied(InputPathResolver.Path path, boolean uAppliedAvailable) {
        return path == InputPathResolver.Path.SLAVE_SP_TO_PV && uAppliedAvailable ? InputPathResolver.Path.OP_TO_PV : path;
    }

    public static ModelEstimator forPath(InputPathResolver.Path path, EventType type, ModelFamily family) {
        String l = legality(path, type, family);
        if ("PEM_REQUIRED_FOR_CLOSED_LOOP".equals(l)) return new ClosedLoopPemEstimator();
        if ("PEM_RATE_FOR_INTEGRATING".equals(l)) return new ClosedLoopIntegratingEstimator();
        if (!"OK".equals(l)) return null;
        return family.integrating() ? new IntegratingEstimator() : new OutputErrorEstimator();
    }
}
