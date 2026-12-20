package com.ams.flink.cplm.response;

import com.ams.flink.cplm.response.event.ResponseEvent;

import java.util.ArrayList;
import java.util.List;

/**
 * The settle decision and the pre-step noise of a {@link ResponseCapture} over its ring of rows
 * {@code [tS, pv, sp, uApplied, valid(1/0), modeAuto(1/0)]} (moved out of it verbatim, CHG-442, to keep the file small).
 */
final class CaptureSettle {
    private CaptureSettle() {
    }

    /**
     * The capture may close as settled only when the tail is BOTH a stable endpoint support (range within
     * stableBandEu over tailDwellS, spec §2.5 endpoints) AND inside the settle band around that endpoint for the
     * whole tail dwell - the same B_resp = max(abs, rel x |dy|, noise floor) the metric uses. Closing on the range
     * test alone left settle_response right-censored on captures the job itself had declared settled (lab, 2B).
     * CHG-204: both bands are in the loop's units and widen to its pre-step noise band (ResponseScale) from the
     * noise sigma stored on the event at detection; the metric (ResponseEvaluator) reads the same stored value for
     * its settle, baseline and endpoint bands, so the job's settle decision and settle_response use the same band.
     */
    static boolean settled(List<double[]> ring, ResponseJobConfig cfg, ResponseEvent e, double nowS) {
        if (e == null) return false;
        double t0 = e.t0Ms / 1000.0;
        if (nowS - t0 < cfg.minCaptureS) return false;
        double from = nowS - cfg.tailDwellS;
        List<Double> tail = new ArrayList<>();
        for (int i = ring.size() - 1; i >= 0; i--) {
            double[] row = ring.get(i);
            if (row[0] < from) break;
            if (row[4] == 0) continue;
            tail.add(row[1]);
        }
        if (tail.size() < 3) return false;
        double min = Double.POSITIVE_INFINITY, max = Double.NEGATIVE_INFINITY;
        for (double v : tail) {
            min = Math.min(min, v);
            max = Math.max(max, v);
        }
        ResponseScale scale = ResponseScale.of(cfg);
        if (max - min > scale.stableBandEu(e.preNoiseSigmaEu)) return false;
        double yss = median(tail);
        List<Double> pre = new ArrayList<>();
        for (double[] row : ring) if (row[0] >= t0 - cfg.preSupportS && row[0] < t0 && row[4] > 0) pre.add(row[1]);
        double dy = pre.size() >= 3 ? yss - median(pre) : 0;
        double band = com.ams.flink.cplm.response.metrics.Settling.responseBand(scale.absSettlingBandEu(), cfg.relSettlingBand, dy, scale.noiseFloorEu(e.preNoiseSigmaEu));
        // the settle dwell is measured from the band ENTRY - the earliest sample from which every later sample is
        // in band - exactly as the metric measures it; "every sample inside the trailing window is in band" is
        // weaker when the window's start falls between samples (lab: entry 4.3 s inside the window -> censored)
        double entry = Double.NaN;
        for (int i = ring.size() - 1; i >= 0; i--) {
            double[] row = ring.get(i);
            if (row[0] < t0) break;
            if (row[4] == 0) continue;
            if (Math.abs(row[1] - yss) > band) break;
            entry = row[0];
        }
        return !Double.isNaN(entry) && nowS - entry >= cfg.tailDwellS;
    }

    /** CHG-204: the PV noise sigma before t0 on the samples the event dataset counts valid (good, AUTO), as the metric would read it. */
    static double preNoiseSigma(List<double[]> ring, ResponseJobConfig cfg, double t0) {
        List<double[]> rows = new ArrayList<>();
        for (double[] row : ring) if (row[0] >= t0 - cfg.preSupportS && row[0] < t0) rows.add(row);
        int m = rows.size();
        double[] t = new double[m], y = new double[m];
        boolean[] v = new boolean[m];
        for (int i = 0; i < m; i++) {
            double[] row = rows.get(i);
            t[i] = row[0];
            y[i] = row[1];
            v[i] = row[4] > 0 && row[5] > 0;
        }
        return ResponseScale.preStepNoiseSigma(t, y, v, t0, cfg.preSupportS);
    }

    private static double median(List<Double> vals) {
        List<Double> s = new ArrayList<>(vals);
        java.util.Collections.sort(s);
        int n = s.size();
        return n % 2 == 1 ? s.get(n / 2) : 0.5 * (s.get(n / 2 - 1) + s.get(n / 2));
    }
}
