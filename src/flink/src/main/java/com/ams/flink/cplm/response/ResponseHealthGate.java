package com.ams.flink.cplm.response;

import com.ams.flink.cplm.fusion.HealthFusion;
import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.health.HealthEffects;
import com.ams.flink.cplm.health.HealthTimeline;
import com.ams.flink.cplm.health.LaneShare;
import com.ams.flink.cplm.response.event.ResponseEvent;

/**
 * CHG-308 / CHG-309 (loop types H2 design section 9, the System Response hook): an event captured while the loop's PV
 * measurement or one of its valve positioners was not usable must never teach a model (G12). One rule for the live
 * Response job and the bounded replay (response recalculation), read from the loop's H2 timeline across the event - from
 * its pre-support to its end (or to now while it is open):
 * <ul>
 *   <li>CHG-410 / CHG-414 (R02 12.2, 12.3; H4, H10): the PV transmitter invalid (F / BAD) or in a function check /
 *       simulation (C) for ANY time of the span blocks - the event's samples hold that time (E13: a simulated PV equal to
 *       SP would teach a perfect model). This applies in WATCH too: watching validates new policy, it never lets
 *       unusable or simulated data teach a model. Reason {@code PV_MEASUREMENT_INVALID:<device>} or
 *       {@code PV_FUNCTION_CHECK:<device>} (the measurement, never "transmitter failed");</li>
 *   <li>an own valve positioner invalid (F) or in C for any time of the span: {@code POSITIONER_INVALID:<device>} /
 *       {@code POSITIONER_FUNCTION_CHECK:<device>} - H2 policy, applied under ENFORCE, a note under WATCH;</li>
 *   <li>a cascade partner's devices do not block (they limit, H2 section 4); S / M / stale / not checked do not block;</li>
 *   <li>applied: the open event is censored HEALTH_INELIGIBLE ({@code CaptureStateMachine.onHealthIneligible}, through
 *       {@link ResponseCapture#setHealthIneligible}) and no new event opens while it lasts; the result names the reason in
 *       {@code health_exclusions};</li>
 *   <li>not applied (a positioner under WATCH): the capture and the result are exactly as without health; the result
 *       carries {@code health_watch_note} ("WOULD_EXCLUDE:" + reason).</li>
 * </ul>
 * Records written before H2 (no switch on them) never block here: the Response job had no health before.
 */
public final class ResponseHealthGate {
    public static final String WOULD_EXCLUDE = "WOULD_EXCLUDE:";

    private ResponseHealthGate() {
    }

    /** What health does to a span: the reason it blocks learning, and whether it is applied (enforced). */
    public static final class Decision {
        public final String reason;
        public final boolean enforced;

        Decision(String reason, boolean enforced) {
            this.reason = reason;
            this.enforced = enforced;
        }
    }

    /** The decision over [fromMs, toMs); null when nothing blocks (no H2 health, no linked device, or all usable). */
    public static Decision judge(HealthTimeline t, long fromMs, long toMs) {
        if (t == null || !t.isH2() || toMs <= fromMs) return null;
        HealthFusion.Choice c = HealthFusion.choose(t, fromMs, toMs);
        HealthLanes h = c.watched != null ? c.watched : c.applied;
        String pv = pvReason(h);
        if (pv != null) return new Decision(pv, true);                      // CHG-410: the used PV - in WATCH too
        String positioner = positionerReason(h);
        return positioner == null ? null : new Decision(positioner, c.enforced);
    }

    /** The PV transmitter invalid or in a function check for any time of the span, or null. */
    static String pvReason(HealthLanes h) {
        if (h == null || !h.windowed) return null;
        LaneShare pv = HealthEffects.pvLane(h);
        if (pv == null) return null;
        if (pv.fail > 0) return "PV_MEASUREMENT_INVALID:" + pv.deviceId;
        if (pv.functionCheck > 0) return "PV_FUNCTION_CHECK:" + pv.deviceId;
        return null;
    }

    /** An own positioner invalid, then one in a function check, for any time of the span, or null. */
    static String positionerReason(HealthLanes h) {
        if (h == null || !h.windowed) return null;
        for (LaneShare s : h.laneShares().values()) {
            if (!s.partner() && s.positioner() && s.fail > 0) return "POSITIONER_INVALID:" + s.deviceId;
        }
        for (LaneShare s : h.laneShares().values()) {
            if (!s.partner() && s.positioner() && s.functionCheck > 0) return "POSITIONER_FUNCTION_CHECK:" + s.deviceId;
        }
        return null;
    }

    /** Why these lanes may not teach a model (PV first, then the positioners), or null. */
    static String blockReason(HealthLanes h) {
        String pv = pvReason(h);
        return pv != null ? pv : positionerReason(h);
    }

    /**
     * Before an own sample enters the capture: in ENFORCE, a block over the open event (from its pre-support to this
     * sample) or over the span a new event would use (pre-support + step dwell back from this sample) censors / holds the
     * capture. Anything else leaves the flag false - the capture runs exactly as without health.
     */
    public static void beforeSample(ResponseCapture c, HealthTimeline t, double tS) {
        if (t == null || !t.isH2()) {
            c.setHealthIneligible(false);
            return;
        }
        ResponseJobConfig cfg = c.config();
        ResponseEvent open = c.machine().open();
        double fromS = open != null ? open.t0Ms / 1000.0 - cfg.preSupportS : tS - cfg.preSupportS - cfg.eventDwellS;
        Decision d = judge(t, Math.round(fromS * 1000.0), Math.round(tS * 1000.0) + 1);
        c.setHealthIneligible(d != null && d.enforced);
    }

    /** After evaluation: the reason on a health-censored result (ENFORCE), or the would-be note (WATCH). */
    public static void onResult(G12Result r, ResponseCapture.Closed closed, HealthTimeline t, double preSupportS) {
        if (r == null || closed == null || t == null || !t.isH2()) return;
        ResponseEvent e = closed.event;
        double endMs = Double.isFinite(e.tEndMs) ? e.tEndMs : e.t0Ms;
        Decision d = judge(t, Math.round(e.t0Ms - preSupportS * 1000.0), Math.round(endMs) + 1);
        if (d == null) return;
        if (d.enforced) {
            if (!r.healthExclusions.contains(d.reason)) r.healthExclusions.add(d.reason);
        } else {
            r.healthWatchNote = WOULD_EXCLUDE + d.reason;
        }
    }
}
