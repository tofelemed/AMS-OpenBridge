package com.ams.flink.cplm.structure;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Locale;
import java.util.function.BooleanSupplier;

/**
 * CHG-269 / CHG-270 (loop types Phase 2, items 2.6 and 2.7): who owns a cascade's problem. SME review R02 (workstream A)
 * replaced "the first rule that fits wins" with eligible evidence and a list of candidate causes:
 *
 * <ol>
 *   <li><b>Instrument (H1, CHG-390, R02 sections 6 / 12.4 / 16, T38)</b>: a measurement that is not valid (bad-quality share,
 *       or the device state at fusion) - or a failed slave positioner under "valve position does not follow" - is an
 *       instrument issue ({@link Cause#INSTRUMENT}, the slave first when both). It inhibits ONLY the checks that use that
 *       signal ({@link PairAssessment#inhibitedChecks}); the partner's finding that does not use it is kept as the
 *       {@link PairAssessment#independentCause} (a slave valve fault while the master PV is bad = two issues). A bad master
 *       PV leaves the slave's own tracking judged, marked UPSTREAM_DEMAND_NOT_VALID.</li>
 *   <li>Cascade closed below {@link RoleDefaults#CAUSE_MIN_CLOSED_SHARE} -> CASCADE_NOT_CLOSED (only the state is shown).</li>
 *   <li>The evidence then raises hypotheses ({@link PairHypothesis}); a primary cause is kept only where evidence supports
 *       it, otherwise the result is {@link PairAssessment#unresolved} (M3, CHG-396):
 *       <ul>
 *         <li>slave valve: SUPPORTED by a valid valve position that does not follow its output, or by the engine's stiction
 *             multi-evidence; a shape alone (geometry / FFT / ACF) is only a CANDIDATE, "valve suspected" (H6, CHG-392);</li>
 *         <li>slave cycles in AUT on a quiet SP: the cycle enters at the inner loop (tuning or a disturbance: unresolved);</li>
 *         <li>slave at a limit / not following (its own time, CHG-275): an OBSERVATION with candidate explanations - supply,
 *             upstream demand, valve, tuning (M2, CHG-395) - never a named capacity or tuning cause;</li>
 *         <li>speed ratio POOR: the cause TOO_CLOSE_IN_SPEED only from an identified, validated model; the Ti proxy and
 *             CANDIDATE models are advisory (M1, CHG-394);</li>
 *         <li>both cycle with the same period while the slave follows, or the master's output swing drives the slave to a
 *             limit: MASTER_TUNING_OR_DISTURBANCE (tuning versus disturbance unresolved);</li>
 *         <li>otherwise NOT_DECIDED: counted once (on the slave), unresolved.</li>
 *       </ul>
 *       The primary keeps the SME order above, so every existing cause code and its counted loop stay as the UI reads them.</li>
 * </ol>
 *
 * A healthy closed cascade is NO_PAIR_PROBLEM and each loop keeps its own verdict. One problem per pair (2.7):
 * {@link PairAssessment#countedOnLoopId} names the single loop the primary problem is counted on.
 */
public final class CauseRules {

    public enum Cause {
        INSTRUMENT, CASCADE_NOT_CLOSED, SLAVE_VALVE, SLAVE_CYCLES, SLAVE_LIMITED_OR_NOT_FOLLOWING, TOO_CLOSE_IN_SPEED,
        MASTER_TUNING_OR_DISTURBANCE, NOT_DECIDED, NO_PAIR_PROBLEM
    }

    private CauseRules() {
    }

    /** The evidence the rules gather before naming anything. */
    private static final class Findings {
        final List<String> instrumentLoops = new ArrayList<>(), instrumentReasons = new ArrayList<>();
        final List<String> inhibited = new ArrayList<>(), observations = new ArrayList<>();
        final List<PairHypothesis> hypotheses = new ArrayList<>();

        void instrument(String loop, String reason) {
            if (!instrumentLoops.contains(loop)) {
                instrumentLoops.add(loop);
                instrumentReasons.add(reason);
            }
        }

        void inhibit(String... checks) {
            for (String c : checks) if (!inhibited.contains(c)) inhibited.add(c);
        }

        void observe(String o) {
            if (!observations.contains(o)) observations.add(o);
        }

        void hypothesis(String cause, String loop, String status, String[] supporting, String... contradicting) {
            PairHypothesis.add(hypotheses, PairHypothesis.of(cause, loop, status, supporting, contradicting));
        }
    }

    /** The eligible evidence of one window (each false when the signal it uses is not valid). */
    private static final class Evidence {
        boolean masterInvalid, slaveInvalid, vpBad, masterCycles, slaveCycles, notFollowing, limitedOwn, swingLimit;
    }

    /**
     * Decides the cause on {@code a} (its pair measures already filled).
     *
     * @param health     instrument health per loop ({@link PairHealthInput#NONE} in the Long job; the device states at fusion)
     * @param slaveShape the valve-shape evaluation (sets {@link PairAssessment#slaveShapeState}; true = a shape found), run
     *                   only when the pair has a problem, no valid valve position explains it and the slave PV is valid
     */
    public static void decide(PairAssessment a, PairHealthInput health, long start, long end, BooleanSupplier slaveShape) {
        String m = a.masterLoopId, s = a.slaveLoopId;
        PairHealthInput h = health == null ? PairHealthInput.NONE : health;
        boolean masterDevice = h.measurement(m, start, end) == PairHealthInput.Validity.INVALID;
        boolean slaveDevice = h.measurement(s, start, end) == PairHealthInput.Validity.INVALID;
        boolean vpObserved = "VP_NOT_FOLLOWING".equals(a.slaveVpState);
        boolean positionerInvalid = vpObserved && h.positioner(s, start, end) == PairHealthInput.Validity.INVALID;
        Evidence e = new Evidence();
        e.masterInvalid = a.masterBadShare >= RoleDefaults.INSTRUMENT_BAD_SHARE || masterDevice;
        e.slaveInvalid = a.slaveBadShare >= RoleDefaults.INSTRUMENT_BAD_SHARE || slaveDevice;
        Findings f = new Findings();
        // 1. instrument issues (the slave first): each inhibits only the checks that use its signal
        if (e.slaveInvalid) {
            f.instrument(s, slaveDevice ? "slave transmitter failed (device state)" : "slave measurement not valid");
            f.inhibit("SLAVE_CYCLE", "SLAVE_CYCLES_ALONE", "SLAVE_FOLLOW", "SLAVE_LIMIT", "SLAVE_SHAPE", "WHO_LEADS", "SAME_PERIOD");
        }
        if (e.masterInvalid) {
            f.instrument(m, masterDevice ? "master transmitter failed (device state)" : "master measurement not valid");
            f.inhibit("MASTER_CYCLE", "MASTER_SWING", "WHO_LEADS", "SAME_PERIOD");
            f.observe("UPSTREAM_DEMAND_NOT_VALID");
        }
        if (positionerInvalid) {
            f.instrument(s, "slave valve positioner failed (device state)");
            f.inhibit("SLAVE_VP");
        }
        // 2. cascade not closed: only the state is shown
        if (a.closedShare < RoleDefaults.CAUSE_MIN_CLOSED_SHARE) {
            if (!f.instrumentLoops.isEmpty()) instrument(a, f, false);
            else set(a, Cause.CASCADE_NOT_CLOSED, null, null, false, "cascade closed " + pct(a.closedShare) + " of the window");
            write(a, f);
            return;
        }
        // 3. the eligible evidence
        e.masterCycles = !e.masterInvalid && Double.isFinite(a.masterPeriodS);
        e.slaveCycles = !e.slaveInvalid && Double.isFinite(a.slavePeriodS);
        e.notFollowing = !e.slaveInvalid && "NOT_FOLLOWING".equals(a.followState);
        e.vpBad = vpObserved && !positionerInvalid;
        e.limitedOwn = !e.slaveInvalid && a.slaveLimited;
        e.swingLimit = !e.masterInvalid && a.slaveLimitedSwingShare >= RoleDefaults.SLAVE_LIMITED_MIN_SHARE;   // NaN: false
        boolean problem = e.masterCycles || e.slaveCycles || e.limitedOwn || e.notFollowing || e.vpBad || e.swingLimit;
        if (!problem) {
            if (!f.instrumentLoops.isEmpty()) instrument(a, f, false);
            else set(a, Cause.NO_PAIR_PROBLEM, null, null, false, "");
            write(a, f);
            return;
        }
        evidence(a, f, e, slaveShape);
        primary(a, f, e);
        if (!f.instrumentLoops.isEmpty()) instrument(a, f, true);
        write(a, f);
    }

    /** The hypotheses the eligible evidence raises. */
    private static void evidence(PairAssessment a, Findings f, Evidence e, BooleanSupplier slaveShape) {
        String m = a.masterLoopId, s = a.slaveLoopId;
        if (e.vpBad) {
            f.hypothesis("SLAVE_VALVE", s, PairHypothesis.SUPPORTED, new String[]{"VP_NOT_FOLLOWING"});
        } else if (!e.slaveInvalid && slaveShape != null && slaveShape.getAsBoolean()) {
            if ("STICTION_QUALIFIED".equals(a.slaveShapeState)) {
                f.hypothesis("SLAVE_VALVE", s, PairHypothesis.SUPPORTED, new String[]{"STICTION_QUALIFIED_SHAPE"});
            } else {
                a.slaveShapeState = "SHAPE_FOUND";
                f.hypothesis("SLAVE_VALVE", s, PairHypothesis.CANDIDATE, new String[]{"VALVE_SHAPE_ONLY"},
                        "NO_VALID_VP", "NO_STICTION_MULTI_EVIDENCE");
                f.observe("VALVE_SUSPECTED");
            }
        }
        if (!e.slaveInvalid && "TRUE".equals(a.slaveCyclesAlone)) {
            f.observe("SLAVE_CYCLES_ON_QUIET_SP");
            f.hypothesis("SLAVE_TUNING", s, PairHypothesis.CANDIDATE, new String[]{"SLAVE_CYCLES_ON_QUIET_SP"});
            f.hypothesis("SHARED_DISTURBANCE", null, PairHypothesis.CANDIDATE, new String[]{"SLAVE_CYCLES_ON_QUIET_SP"});
        }
        // CHG-275: only the slave's own evidence - limit time and follow error while the master does not swing
        boolean swingSeen = !e.masterInvalid && a.masterSwingShare > 0;                          // NaN (older record): false
        boolean notFollowingOwn = !swingSeen ? e.notFollowing
                : !e.slaveInvalid && a.followOutsideCalmShare > RoleDefaults.FOLLOW_OUTSIDE_MAX_SHARE;   // NaN: false
        if (e.limitedOwn || notFollowingOwn) {
            if (e.limitedOwn) f.observe("SLAVE_AT_LIMIT");
            if (notFollowingOwn) f.observe("SLAVE_NOT_FOLLOWING");
            String[] seen = {e.limitedOwn ? "SLAVE_AT_LIMIT" : "SLAVE_NOT_FOLLOWING"};
            f.hypothesis("SUPPLY_OR_CAPACITY", s, PairHypothesis.CANDIDATE, seen);
            f.hypothesis("UPSTREAM_DEMAND", m, PairHypothesis.CANDIDATE, seen);
            f.hypothesis("SLAVE_VALVE", s, PairHypothesis.CANDIDATE, seen);
            f.hypothesis("SLAVE_TUNING", s, PairHypothesis.CANDIDATE, seen);
        }
        if ("POOR".equals(a.speedRatioState)) {
            String method = a.speedEstimationMethod == null ? SpeedEvidence.TI_PROXY : a.speedEstimationMethod;
            if (SpeedEvidence.confirms(a)) {
                f.hypothesis("TOO_CLOSE_IN_SPEED", m, PairHypothesis.SUPPORTED, new String[]{"SPEED_RATIO_POOR", method});
            } else {
                f.hypothesis("TOO_CLOSE_IN_SPEED", m, PairHypothesis.CANDIDATE, new String[]{"SPEED_RATIO_POOR", method},
                        "PROVISIONAL_SPEED_EVIDENCE");
            }
        }
        boolean samePeriod = !e.slaveInvalid && "FOLLOWS".equals(a.followState) && e.masterCycles && e.slaveCycles
                && PairSignals.samePeriod(a.masterPeriodS, a.slavePeriodS);
        if (samePeriod || e.swingLimit) {
            String[] why = samePeriod ? new String[]{"SAME_PERIOD", "SLAVE_FOLLOWS"} : new String[]{"MASTER_SWING_DRIVES_SLAVE_TO_LIMIT"};
            f.hypothesis("MASTER_TUNING", m, PairHypothesis.CANDIDATE, why);
            f.hypothesis("SHARED_DISTURBANCE", null, PairHypothesis.CANDIDATE, why);
        }
    }

    /** The primary cause in the SME order, kept only where evidence supports it (otherwise unresolved). */
    private static void primary(PairAssessment a, Findings f, Evidence e) {
        String m = a.masterLoopId, s = a.slaveLoopId;
        PairHypothesis valve = PairHypothesis.find(f.hypotheses, "SLAVE_VALVE");
        if (valve != null && valve.supported()) {
            set(a, Cause.SLAVE_VALVE, s, m, true, e.vpBad ? "slave valve position does not follow its output"
                    : "slave valve stiction evidence (shape with corners and two other evidences) while it controlled");
            return;
        }
        if (f.observations.contains("SLAVE_CYCLES_ON_QUIET_SP")) {
            set(a, Cause.SLAVE_CYCLES, s, m, true, "slave cycles in AUT on a quiet set point (tuning or a disturbance at the inner loop)");
            a.unresolved = true;
            return;
        }
        if (f.observations.contains("SLAVE_AT_LIMIT") || f.observations.contains("SLAVE_NOT_FOLLOWING")) {
            set(a, Cause.SLAVE_LIMITED_OR_NOT_FOLLOWING, s, m, true,
                    (e.limitedOwn ? "slave at a limit" : "slave does not follow") + " (an observation: supply, demand, valve or tuning)");
            a.unresolved = true;
            return;
        }
        PairHypothesis speed = PairHypothesis.find(f.hypotheses, "TOO_CLOSE_IN_SPEED");
        if (speed != null && speed.supported()) {
            set(a, Cause.TOO_CLOSE_IN_SPEED, m, s, true,
                    "speed ratio " + String.format(Locale.ROOT, "%.1f", a.speedRatio) + " (identified models)");
            return;
        }
        PairHypothesis tuning = PairHypothesis.find(f.hypotheses, "MASTER_TUNING");
        if (tuning != null) {
            boolean same = Arrays.asList(tuning.supporting).contains("SAME_PERIOD");
            String reason = same ? "slave follows; both cycle with the same period" + (e.swingLimit
                    ? "; the master's swing drives the slave to a limit " + pct(a.slaveLimitedSwingShare) + " of the closed time" : "")
                    : "the master's output swings (period " + String.format(Locale.ROOT, "%.0f", a.masterSwingPeriodS)
                    + " s) and drives the slave to a limit " + pct(a.slaveLimitedSwingShare) + " of the closed time";
            set(a, Cause.MASTER_TUNING_OR_DISTURBANCE, m, s, true, reason + " (tuning or a disturbance)");
            a.unresolved = true;
            return;
        }
        set(a, Cause.NOT_DECIDED, null, m, true, "cause not decided");
        a.countedOnLoopId = s;
        a.unresolved = true;
    }

    /**
     * The instrument issue becomes the primary cause (on the first invalid loop); with {@code decided} (the evidence was
     * weighed) a pair finding that does not use the failed signal stays as the independent issue.
     */
    private static void instrument(PairAssessment a, Findings f, boolean decided) {
        String cause = a.cause, loop = a.causeLoopId, reason = a.causeReason;
        boolean keep = decided && !Cause.NOT_DECIDED.name().equals(cause);
        String bad = f.instrumentLoops.get(0);
        set(a, Cause.INSTRUMENT, bad, bad.equals(a.slaveLoopId) ? a.masterLoopId : a.slaveLoopId, true, f.instrumentReasons.get(0));
        if (keep) {
            a.independentCause = cause;
            a.independentCauseLoopId = loop == null ? a.slaveLoopId : loop;
            a.independentCauseReason = reason;
        }
    }

    private static void write(PairAssessment a, Findings f) {
        a.instrumentLoopIds = f.instrumentLoops.toArray(new String[0]);
        a.inhibitedChecks = f.inhibited.toArray(new String[0]);
        a.observations = f.observations.toArray(new String[0]);
        a.hypotheses = f.hypotheses.toArray(new PairHypothesis[0]);
    }

    /**
     * H2 (CHG-303) + R02 H1 (CHG-390): the cause from the device states, applied at fusion where health lives (the Long job,
     * which decided from the samples, has no health input). The rules run again on the record with the device states: an
     * INVALID transmitter of either loop, or a failed slave positioner under "valve position does not follow", is an
     * instrument issue that inhibits only what uses that signal; the partner's independent finding is kept. The shape is not
     * re-evaluated: the record's slave_shape_state is reused. Returns whether the pair changed; UNKNOWN changes nothing.
     */
    public static boolean applyHealth(PairAssessment a, PairHealthInput health, long start, long end) {
        if (a == null || health == null || a.masterLoopId == null || a.slaveLoopId == null) return false;
        String before = signature(a);
        String shape = a.slaveShapeState;
        decide(a, health, start, end, () -> "SHAPE_FOUND".equals(shape) || "STICTION_QUALIFIED".equals(shape));
        return !before.equals(signature(a));
    }

    private static String signature(PairAssessment a) {
        return a.cause + "|" + a.causeLoopId + "|" + a.countedOnLoopId + "|" + a.causeReason + "|" + a.independentCause + "|"
                + a.independentCauseLoopId + "|" + (a.instrumentLoopIds == null ? "" : String.join(",", a.instrumentLoopIds));
    }

    private static void set(PairAssessment a, Cause c, String cause, String affected, boolean problem, String reason) {
        a.cause = c.name();
        a.causeLoopId = cause;
        a.affectedLoopId = affected;
        a.countedOnLoopId = cause;
        a.problemExists = problem;
        a.causeReason = reason;
        a.unresolved = false;
        a.independentCause = null;
        a.independentCauseLoopId = null;
        a.independentCauseReason = null;
    }

    private static String pct(double share) {
        return Math.round(share * 100) + " %";
    }
}
