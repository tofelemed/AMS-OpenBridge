package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.response.ResponseJobConfig;
import com.ams.flink.cplm.structure.CascadeState;
import com.ams.flink.cplm.structure.CompoundMode;

/**
 * CHG-290 (loop types Phase 3, items 3.1 and 3.3): which samples of a cascade member a System Response event is captured
 * on, and against which input (SME note table 2.3 "Response to SP changes": master = outer model, slave = inner model;
 * loop-types-centum-mode-logic.md: the slave's mode decides closed or open; the master's output range = the slave SP range).
 *
 * <ul>
 *   <li><b>Slave (inner model):</b> its own output (VP when usable, else OP) to its PV, as a standalone loop - captured in the
 *       job's capture modes (AUT) and, as its normal mode, in CAS / RCAS. A set-point step while in CAS / RCAS came from the
 *       master: event type CASCADE_SP_STEP (the closed-loop method, as a servo step). CHG-442: the master writes that set point all
 *       the time, so a further move during the event turns it into a ROUTINE_IDENTIFICATION window from the same step (fitted
 *       SP-excited with the closed-loop method) instead of superseding it again and again (ResponseCapture, RoutineWindow).
 *       CHG-443: its OP moves open no input test (it is in automatic or cascade: closed loop).</li>
 *   <li><b>Master (outer model):</b> only while the cascade is CLOSED ({@link CascadeState}: slave CAS / RCAS, master
 *       AUT / CAS / RCAS). Its output is the slave's set-point target, not a valve: input path SLAVE_SP_TO_PV with the
 *       master's own OP as the applied input (CENTUM scaling makes it the slave SP), never a VP. Leaving CLOSED during an
 *       event censors it CASCADE_NOT_CLOSED. An unknown slave mode (no partner sample within 30 s) is not CLOSED:
 *       no event opens on it. CHG-447: under an event already open it holds the last known slave mode instead
 *       ({@link CascadeResponseStep}) - only a slave mode seen not closed censors.
 *       CHG-440: only its set-point steps open events ({@link RoleInput#referenceOnly}) - while closed the master is in
 *       automatic and its OP moves are feedback, so an OP move is never an input test there.</li>
 * </ul>
 */
public final class CascadeResponseRules {
    /** The command path of a master in a closed cascade (InputPathResolver: SLAVE_SP_TO_PV, applied input available). */
    public static final String COMMAND_PATH_MASTER = "SLAVE_SP_WHILE_CLOSED";
    /** The capture's default command path (a loop that leaves a cascade gets it back). */
    public static final String COMMAND_PATH_DEFAULT = "OP_TO_VALVE";
    /** The censor reason of a master event whose cascade opened. */
    public static final String CENSOR_NOT_CLOSED = "CASCADE_NOT_CLOSED";

    private CascadeResponseRules() {
    }

    /** The cascade state at an instant from this loop's and its partner's mode (the slave decides). */
    public static CascadeState state(CascadeRole r, String ownMode, String partnerMode) {
        return r.master() ? CascadeState.of(partnerMode, ownMode) : CascadeState.of(ownMode, partnerMode);
    }

    /** How the sample enters the capture. */
    public static RoleInput input(CascadeRole r, String ownMode, String partnerMode, ResponseJobConfig cfg) {
        if (r.master()) {
            boolean closed = state(r, ownMode, partnerMode) == CascadeState.CLOSED;
            return new RoleInput(closed, true, false, true, COMMAND_PATH_MASTER, false, true);   // CHG-440: set-point steps only
        }
        CompoundMode.Word w = CompoundMode.actual(ownMode);
        boolean remote = w == CompoundMode.Word.CAS || w == CompoundMode.Word.RCAS;
        return new RoleInput(remote || cfg.capturesIn(ownMode), false, remote, false, null);
    }
}
