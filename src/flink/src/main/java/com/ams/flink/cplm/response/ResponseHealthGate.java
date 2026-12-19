package com.ams.flink.cplm.response;

import com.ams.flink.cplm.fusion.HealthFusion;
import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.health.HealthEffects;
import com.ams.flink.cplm.health.HealthTimeline;
import com.ams.flink.cplm.health.LaneShare;
import com.ams.flink.cplm.response.event.ResponseEvent;

/**
 * CHG-308 / CHG-309 (loop types H2 design section 9, the System Response hook): an event captured while the loop's PV
 * transmitter or one of its valve positioners was in F (failed) or C (function check: calibration, simulation) must never
 * teach a model (G12). One rule for the live Response job and the bounded replay (response recalculation):
 * <ul>
 *   <li>the health is the loop's H2 timeline read across the event - from its pre-support to its end (or to now while it is
 *       open) - through the fusion stage's own choice ({@link HealthFusion#choose}: the switch at the span's end decides);</li>
 *   <li>blocking: the PV transmitter lane, or a positioner lane of this loop, in F or C for at least
 *       {@link HealthEffects#MATERIAL_SHARE} of the span ({@link HealthEffects#pvFails} / {@link HealthEffects#positionerFails}
 *       - F for half the span - are the strongest cases); a shorter fault is the H2 "short fault" note and changes nothing;
 *       a cascade partner's devices do not block (they limit, H2 section 4);</li>
 *   <li>ENFORCE: the open event is censored HEALTH_INELIGIBLE ({@code CaptureStateMachine.onHealthIneligible}, through
 *       {@link ResponseCapture#setHealthIneligible}) and no new event opens while it lasts; the result names the reason in
 *       {@code health_exclusions};</li>
 *   <li>WATCH (the default) or no linked device: the capture and the result are exactly as without health; under WATCH a
 *       result whose event would have been excluded carries {@code health_watch_note} ("WOULD_EXCLUDE:" + reason).</li>
 * </ul>
 * Records written before H2 (no switch on them) never block here: the Response job had no health before.
 */
public final class ResponseHealthGate {
    public static final String WOULD_EXCLUDE = "WOULD_EXCLUDE:";

    private ResponseHealthGate() {
    }

    /** What health does to a span: the reason it blocks learning, and whether the switch enforces it. */
    public static final class Decision {
        public final String reason;
        public final boolean enforced;

        Decision(String reason, boolean enforced) {
            this.reason = reason;
            this.enforced = enforced;
        }
    }

    /** The decision over [fromMs, toMs); null when nothing blocks (no H2 health, no linked device, or healthy enough). */
    public static Decision judge(HealthTimeline t, long fromMs, long toMs) {
        if (t == null || !t.isH2() || toMs <= fromMs) return null;
        HealthFusion.Choice c = HealthFusion.choose(t, fromMs, toMs);
        String reason = blockReason(c.enforced ? c.applied : c.watched);
        return reason == null ? null : new Decision(reason, c.enforced);
    }

    /**
     * Why these lanes may not teach a model, or null: the PV transmitter, then the positioners, each failed (F) or in a
     * function check (C) for at least the material share of the span.
     */
    static String blockReason(HealthLanes h) {
        if (h == null || !h.windowed) return null;
        LaneShare pv = h.share("PV");
        if (HealthEffects.pvFails(h)) return "PV_TRANSMITTER_FAILED:" + pv.deviceId;
        String r = pv != null && pv.transmitter() ? material(pv, "PV_TRANSMITTER") : null;
        if (r != null) return r;
        if (HealthEffects.positionerFails(h)) {
            for (LaneShare s : h.laneShares().values()) {
                if (s.positioner() && s.fail >= HealthEffects.BLOCK_SHARE) return "POSITIONER_FAILED:" + s.deviceId;
            }
        }
        for (LaneShare s : h.laneShares().values()) {
            if (s.partner() || !s.positioner()) continue;
            r = material(s, "POSITIONER");
            if (r != null) return r;
        }
        return null;
    }

    private static String material(LaneShare s, String what) {
        if (s.fail + s.functionCheck < HealthEffects.MATERIAL_SHARE) return null;
        return what + (s.fail >= s.functionCheck ? "_FAILED:" : "_FUNCTION_CHECK:") + s.deviceId;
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
