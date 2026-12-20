package com.ams.flink.cplm.response.cascade;

/**
 * CHG-290 (loop types Phase 3): how one sample of a cascade member enters the System Response capture, in place of the
 * standalone rule ({@code ResponseJobConfig.capturesIn(mode)}, VP when usable else OP, today's command path). Built per
 * sample by {@link CascadeResponseRules#input}; never stored, so the capture's checkpointed state is unchanged. A null
 * RoleInput is the standalone rule.
 */
public final class RoleInput {
    /** The sample counts for capture (the slave: AUT / CAS / RCAS; the master: the cascade is CLOSED). */
    public final boolean capture;
    /** The master: its own OP is the applied input (the slave SP target), never a VP. */
    public final boolean forceOp;
    /**
     * The slave in CAS / RCAS: a set-point step comes from the master (event type CASCADE_SP_STEP); CHG-442: a further move
     * while it is open makes it a routine-identification window, not a superseding step.
     */
    public final boolean remoteReference;
    /** The master: leaving capture censors the open event CASCADE_NOT_CLOSED (else MODE_TRANSFER, as today). */
    public final boolean cascadeLeave;
    /** The command path the capture resolves its input path from; null keeps the capture's own. */
    public final String commandPath;
    /**
     * CHG-365 (loop types Phase 5, item 5.6): an override candidate that is not selected - leaving capture censors the open
     * event NOT_SELECTED (else MODE_TRANSFER, as today).
     */
    public final boolean selectorLeave;
    /**
     * CHG-440 (lab 20 Dec, cascade-sp-steps): only set-point (reference) events open; the applied input's moves open none. A
     * cascade master captures only while closed, i.e. in automatic, so every move of its OP is the controller's feedback, never
     * an exogenous test: an input-test event there was fitted open loop on closed-loop data (outer tau pinned at the 7200 s
     * bound) and, while open, hid the master's set-point steps - the outer model's real events.
     */
    public final boolean referenceOnly;

    public RoleInput(boolean capture, boolean forceOp, boolean remoteReference, boolean cascadeLeave, String commandPath) {
        this(capture, forceOp, remoteReference, cascadeLeave, commandPath, false);
    }

    public RoleInput(boolean capture, boolean forceOp, boolean remoteReference, boolean cascadeLeave, String commandPath,
                     boolean selectorLeave) {
        this(capture, forceOp, remoteReference, cascadeLeave, commandPath, selectorLeave, false);
    }

    public RoleInput(boolean capture, boolean forceOp, boolean remoteReference, boolean cascadeLeave, String commandPath,
                     boolean selectorLeave, boolean referenceOnly) {
        this.capture = capture;
        this.forceOp = forceOp;
        this.remoteReference = remoteReference;
        this.cascadeLeave = cascadeLeave;
        this.commandPath = commandPath;
        this.selectorLeave = selectorLeave;
        this.referenceOnly = referenceOnly;
    }
}
