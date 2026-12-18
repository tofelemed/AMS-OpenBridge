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
        return legality(asApplied(path, uAppliedAvailable), type, family);
    }

    public static ModelEstimator forPath(InputPathResolver.Path path, EventType type, ModelFamily family, boolean uAppliedAvailable) {
        return forPath(asApplied(path, uAppliedAvailable), type, family);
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
