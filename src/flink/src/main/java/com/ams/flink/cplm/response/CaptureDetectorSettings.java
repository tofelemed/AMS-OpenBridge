package com.ams.flink.cplm.response;

import com.ams.flink.cplm.response.event.ResponseEventDetector;

/** The event detector's settings of a {@link ResponseCapture} (moved out of it verbatim, CHG-290, to keep the file small). */
final class CaptureDetectorSettings {
    private CaptureDetectorSettings() {
    }

    /** The applied-input step floor: the input is in %, so it is the configured floor on the fallback span, whatever the PV range. */
    static double inputStepFloorEu(ResponseJobConfig cfg) {
        return Math.max(cfg.stepMinInputEu, cfg.stepMinSpanFraction * cfg.fallbackSpanEu);
    }

    /** Applied-input (OP / VP) events: today's settings, on the fallback span. */
    static ResponseEventDetector.Settings input(ResponseJobConfig cfg) {
        ResponseEventDetector.Settings s = new ResponseEventDetector.Settings();
        s.stepMinInputEu = cfg.stepMinInputEu;
        s.stepMinSpanFraction = cfg.stepMinSpanFraction;
        s.span = cfg.fallbackSpanEu;
        s.noiseMultiplier = cfg.noiseMultiplier;
        s.preSupportS = cfg.preSupportS;
        s.eventDwellS = cfg.eventDwellS;
        s.rampMinSlopeEuPerS = cfg.rampMinSlopeEuPerS;
        s.rampMinDurationS = cfg.rampMinDurationS;
        return s;
    }

    /** CHG-204: reference (SP) events, in PV units: the loop's span, and the floor and ramp slope scaled with it. */
    static ResponseEventDetector.Settings reference(ResponseJobConfig cfg) {
        ResponseScale scale = ResponseScale.of(cfg);
        ResponseEventDetector.Settings s = input(cfg);
        s.stepMinInputEu = scale.refStepFloorEu();
        s.span = scale.spanDeclared() ? cfg.pvSpanEu : cfg.fallbackSpanEu;
        s.rampMinSlopeEuPerS = scale.rampMinSlopeEuPerS();
        return s;
    }
}
