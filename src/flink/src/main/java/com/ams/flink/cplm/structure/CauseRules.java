package com.ams.flink.cplm.structure;

import java.util.function.BooleanSupplier;

/**
 * CHG-269 / CHG-270 (loop types Phase 2, items 2.6 and 2.7): who owns a cascade's problem. The SME rules, in order -
 * the first that fits is used (loop-types-and-instrument-health-sme-logic.md section 2.1):
 *
 * <ol>
 *   <li>master or slave measurement not valid -> INSTRUMENT; no control claim</li>
 *   <li>cascade not closed (closed share below {@link RoleDefaults#CAUSE_MIN_CLOSED_SHARE}) -> CASCADE_NOT_CLOSED; no pair
 *       cause, only the state is shown</li>
 *   <li>valve evidence on the slave (its valve position does not follow its output, or its valve shape while its SP is
 *       quiet) -> SLAVE_VALVE; master affected</li>
 *   <li>the slave also cycles while it ran in AUT on a quiet SP -> SLAVE_CYCLES</li>
 *   <li>the slave is at a limit or does not follow -> SLAVE_LIMITED_OR_NOT_FOLLOWING; the master's error is the result</li>
 *   <li>speed ratio {@link RoleDefaults#SPEED_RATIO_POOR_MAX} or less -> TOO_CLOSE_IN_SPEED (a structure problem; counted
 *       on the master, whose tuning is the remedy)</li>
 *   <li>the slave follows well and both cycle with the same period -> MASTER_TUNING_OR_DISTURBANCE; slave affected</li>
 *   <li>otherwise -> NOT_DECIDED: counted once (on the slave), both loops shown</li>
 * </ol>
 *
 * Rules 3-8 run only when the pair HAS a problem (either loop cycles, the slave is limited, does not follow, or its valve
 * position does not follow); a healthy closed cascade is NO_PAIR_PROBLEM and each loop keeps its own verdict.
 * One problem per pair (2.7): {@link PairAssessment#countedOnLoopId} names the single loop the problem is counted on.
 */
public final class CauseRules {

    public enum Cause {
        INSTRUMENT, CASCADE_NOT_CLOSED, SLAVE_VALVE, SLAVE_CYCLES, SLAVE_LIMITED_OR_NOT_FOLLOWING, TOO_CLOSE_IN_SPEED,
        MASTER_TUNING_OR_DISTURBANCE, NOT_DECIDED, NO_PAIR_PROBLEM
    }

    private CauseRules() {
    }

    /**
     * Decides the cause on {@code a} (its pair measures already filled).
     *
     * @param health     instrument health per loop (Phase H2 hook; {@link PairHealthInput#NONE} in Phase 2)
     * @param slaveShape rule 3's valve-shape evidence, evaluated only when rule 3 is reached and the VP gave none
     */
    public static void decide(PairAssessment a, PairHealthInput health, long start, long end, BooleanSupplier slaveShape) {
        String m = a.masterLoopId, s = a.slaveLoopId;
        PairHealthInput h = health == null ? PairHealthInput.NONE : health;
        boolean masterInvalid = a.masterBadShare >= RoleDefaults.INSTRUMENT_BAD_SHARE
                || h.measurement(m, start, end) == PairHealthInput.Validity.INVALID;
        boolean slaveInvalid = a.slaveBadShare >= RoleDefaults.INSTRUMENT_BAD_SHARE
                || h.measurement(s, start, end) == PairHealthInput.Validity.INVALID;
        // 1. instrument (the slave first when both: its measurement is the inner one)
        if (masterInvalid || slaveInvalid) {
            String bad = slaveInvalid ? s : m;
            set(a, Cause.INSTRUMENT, bad, bad.equals(s) ? m : s, true,
                    (slaveInvalid ? "slave" : "master") + " measurement not valid");
            return;
        }
        // 2. cascade not closed: only the state is shown
        if (a.closedShare < RoleDefaults.CAUSE_MIN_CLOSED_SHARE) {
            set(a, Cause.CASCADE_NOT_CLOSED, null, null, false, "cascade closed " + pct(a.closedShare) + " of the window");
            return;
        }
        boolean masterCycles = Double.isFinite(a.masterPeriodS);
        boolean slaveCycles = Double.isFinite(a.slavePeriodS);
        boolean notFollowing = "NOT_FOLLOWING".equals(a.followState);
        boolean vpBad = "VP_NOT_FOLLOWING".equals(a.slaveVpState);
        boolean problem = masterCycles || slaveCycles || a.slaveLimited || notFollowing || vpBad;
        if (!problem) {
            set(a, Cause.NO_PAIR_PROBLEM, null, null, false, "");
            return;
        }
        // 3. slave valve
        if (vpBad || (slaveShape != null && slaveShape.getAsBoolean())) {
            set(a, Cause.SLAVE_VALVE, s, m, true, vpBad ? "slave valve position does not follow its output"
                    : "slave valve shape while its set point was quiet");
            return;
        }
        // 4. the slave cycles on its own
        if ("TRUE".equals(a.slaveCyclesAlone)) {
            set(a, Cause.SLAVE_CYCLES, s, m, true, "slave cycles in AUT on a quiet set point");
            return;
        }
        // 5. slave capacity or tuning
        if (a.slaveLimited || notFollowing) {
            set(a, Cause.SLAVE_LIMITED_OR_NOT_FOLLOWING, s, m, true, a.slaveLimited ? "slave at a limit" : "slave does not follow");
            return;
        }
        // 6. too close in speed
        if ("POOR".equals(a.speedRatioState)) {
            set(a, Cause.TOO_CLOSE_IN_SPEED, m, s, true, "speed ratio " + String.format(java.util.Locale.ROOT, "%.1f", a.speedRatio));
            return;
        }
        // 7. master tuning or an outside disturbance
        if ("FOLLOWS".equals(a.followState) && masterCycles && slaveCycles && PairSignals.samePeriod(a.masterPeriodS, a.slavePeriodS)) {
            set(a, Cause.MASTER_TUNING_OR_DISTURBANCE, m, s, true, "slave follows; both cycle with the same period");
            return;
        }
        // 8. not decided: counted once, on the slave
        set(a, Cause.NOT_DECIDED, null, m, true, "cause not decided");
        a.countedOnLoopId = s;
    }

    /**
     * H2 (CHG-303): cause rule 1 from the device states, applied at fusion where health lives (the Long job, which decided
     * the other rules, has no health input). Rule 1 comes first in the SME order, so an INVALID transmitter of either
     * loop makes the pair's cause INSTRUMENT whatever the Long job found (the slave first when both). A failed slave
     * positioner turns "slave valve position does not follow" (rule 3 from VP evidence) into INSTRUMENT too: a
     * transmitter or positioner fault never confirms a valve fault. Returns whether the pair changed; UNKNOWN changes
     * nothing.
     */
    public static boolean applyHealth(PairAssessment a, PairHealthInput health, long start, long end) {
        if (a == null || health == null || Cause.INSTRUMENT.name().equals(a.cause)) return false;
        String m = a.masterLoopId, s = a.slaveLoopId;
        if (m == null || s == null) return false;
        boolean masterInvalid = health.measurement(m, start, end) == PairHealthInput.Validity.INVALID;
        boolean slaveInvalid = health.measurement(s, start, end) == PairHealthInput.Validity.INVALID;
        if (masterInvalid || slaveInvalid) {
            String bad = slaveInvalid ? s : m;
            set(a, Cause.INSTRUMENT, bad, bad.equals(s) ? m : s, true,
                    (slaveInvalid ? "slave" : "master") + " transmitter failed (device state)");
            return true;
        }
        if (Cause.SLAVE_VALVE.name().equals(a.cause) && "VP_NOT_FOLLOWING".equals(a.slaveVpState)
                && health.positioner(s, start, end) == PairHealthInput.Validity.INVALID) {
            set(a, Cause.INSTRUMENT, s, m, true, "slave valve positioner failed (device state)");
            return true;
        }
        return false;
    }

    private static void set(PairAssessment a, Cause c, String cause, String affected, boolean problem, String reason) {
        a.cause = c.name();
        a.causeLoopId = cause;
        a.affectedLoopId = affected;
        a.countedOnLoopId = cause;
        a.problemExists = problem;
        a.causeReason = reason;
    }

    private static String pct(double share) {
        return Math.round(share * 100) + " %";
    }
}
