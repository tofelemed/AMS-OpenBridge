package com.ams.flink.cplm.response;

import com.ams.flink.cplm.response.event.EventType;
import com.ams.flink.cplm.response.event.ResponseEvent;

import java.util.Collections;

/**
 * CHG-442 (lab 20 Dec 2026, scenario cascade-sp-steps: the pair read INNER_MODEL_MISSING, no speed ratio): a cascade slave in
 * CAS / RCAS takes its set point from the master, which writes it all the time. Its set-point step event was superseded by
 * the next master move (NR-007) again and again, so every event closed CENSORED and no inner model was ever fitted.
 *
 * <p>A closed-loop fit needs no clean step, only an exciting reference (spec §2.4 ROUTINE_IDENTIFICATION: "sufficiently
 * exciting operating data using an eligible closed-loop estimator"; the prediction-error method checks the set point's
 * energy, {@code NO_REFERENCE_EXCITATION} below it). So for a slave in CAS / RCAS (a remote reference) the first further
 * set-point move does not supersede its step event with another step: the step event is still censored
 * SUPERSEDED_BY_EVENT (its step figures are no single step), and a ROUTINE_IDENTIFICATION window opens from the SAME first
 * step, carrying the whole input sequence. The window is never superseded; it closes COMPLETE when the PV settles or when it
 * is {@link ResponseJobConfig#routineWindowS} long, and is fitted SP-excited with the closed-loop method (EstimatorRegistry:
 * PEM, or the integrating PEM). A clean step that settles before the next move stays a CASCADE_SP_STEP, as before; a slave
 * whose set point never steps opens nothing (the pair keeps INNER_MODEL_MISSING). The master and standalone loops are untouched.
 */
final class RoutineWindow {
    private RoutineWindow() {
    }

    /** True when a further set-point move of {@code open} turns it into a routine window instead of a superseding step. */
    static boolean replacesSupersede(boolean remoteReference, ResponseEvent open) {
        return remoteReference && open != null && (open.type == EventType.CASCADE_SP_STEP || open.type == EventType.RAMP_TRACKING);
    }

    /** True for a routine-identification window (never superseded). */
    static boolean isWindow(ResponseEvent e) {
        return e != null && e.type == EventType.ROUTINE_IDENTIFICATION;
    }

    /** The window from {@code open}'s first step, the new move at {@code changeT0S} to {@code changeValue} in its sequence. */
    static ResponseEvent from(ResponseEvent open, String loopId, String bundleHash, double changeT0S, double changeValue) {
        EventType type = EventType.ROUTINE_IDENTIFICATION;
        ResponseEvent w = new ResponseEvent(ResponseEvent.idFor(loopId, (long) open.t0Ms, type, bundleHash), loopId, type, open.pathId,
                open.t0Ms, open.preAmplitude, changeValue, Collections.singletonList(new double[] {changeT0S * 1000, changeValue}));
        w.preNoiseSigmaEu = open.preNoiseSigmaEu;                                // the noise before the chain's first step
        return w;
    }

    /** True when the open window has run its full length (the capture's own maximum when that is shorter). */
    static boolean full(ResponseEvent open, double nowS, ResponseJobConfig cfg) {
        return isWindow(open) && nowS - open.t0Ms / 1000.0 >= Math.min(cfg.routineWindowS, cfg.maxCaptureS);
    }
}
