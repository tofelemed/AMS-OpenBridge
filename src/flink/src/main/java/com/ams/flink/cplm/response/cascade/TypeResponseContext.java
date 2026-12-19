package com.ams.flink.cplm.response.cascade;

import java.io.Serializable;

/**
 * CHG-365 (loop types Phase 5, item 5.6): what a ratio / split range / override / feedforward loop's System Response events
 * are stamped with - the role it ran under and, for the event open now, its start mode, its samples, how many of them saw the
 * loop selected (override) and the feedforward part's range over the event (feedforward). Keyed state of the Response job,
 * new in Phase 5 and written only for such a loop (a standalone or cascade loop never has one).
 *
 * The feedforward part's range covers the event's whole dataset (from its pre-support, t0 - preSupportS): when an event
 * opens (eventDwellS after its step) the range starts from the recent values kept in a small ring ({@link #RING} samples,
 * feedforward loops only), then follows every sample until the event closes.
 *
 * A Flink POJO (public no-arg constructor, public fields of primitives, strings and primitive arrays): no Kryo, POJO
 * schema evolution.
 */
public class TypeResponseContext implements Serializable {
    private static final long serialVersionUID = 1L;
    /** Recent feedforward values kept (at 1 s samples: 8.5 min, more than 2 x pre-support + the event dwell). */
    static final int RING = 512;

    /** {@link TypeRole#signature()} of the role the loop last ran under; null = no such role (the state is cleared). */
    public String signature;
    public String structureId, kind, role;
    /** The open event this context follows; null = none. */
    public String openEventId;
    public String startOwnMode;
    public long startTsMs;
    /** The open event's samples since it opened; of them, those with a selected flag, and those selected (override). */
    public int samples, selectedKnown, selectedSamples;
    /** The feedforward part's lowest / highest value over the open event and the values counted (NaN / 0 = none). */
    public double ffLo = Double.NaN, ffHi = Double.NaN;
    public int ffValues;
    /** The recent feedforward values (instant s, value; NaN = no usable value), a ring of {@link #RING}. */
    public double[] ringT = new double[0], ringV = new double[0];
    public int ringHead, ringSize;

    public TypeResponseContext() {
    }

    void runAs(TypeRole r) {
        signature = r.signature();
        structureId = r.structureId;
        kind = r.kind;
        role = r.role;
    }

    /** A new open event, seen first on the sample at {@code tsMs}; the feedforward range from the ring since {@code fromS}. */
    void start(String eventId, long tsMs, String ownMode, Double sel, double fromS, double nowS) {
        openEventId = eventId;
        startTsMs = tsMs;
        startOwnMode = ownMode;
        samples = 0;
        selectedKnown = 0;
        selectedSamples = 0;
        double[] r = ringRange(fromS, nowS);
        ffLo = r[0];
        ffHi = r[1];
        ffValues = (int) r[2];
        count(sel, Double.NaN);
    }

    /** One sample of the open event (its feedforward value is already in the ring and in the range when it opened). */
    void count(Double sel, double ff) {
        samples++;
        if (sel != null) {
            selectedKnown++;
            if (TypeResponseRules.selected(sel)) selectedSamples++;
        }
        if (Double.isFinite(ff)) {
            ffLo = Double.isNaN(ffLo) ? ff : Math.min(ffLo, ff);
            ffHi = Double.isNaN(ffHi) ? ff : Math.max(ffHi, ff);
            ffValues++;
        }
    }

    void forgetEvent() {
        openEventId = null;
        startOwnMode = null;
        startTsMs = 0;
        samples = 0;
        selectedKnown = 0;
        selectedSamples = 0;
        ffLo = Double.NaN;
        ffHi = Double.NaN;
        ffValues = 0;
    }

    /** Keeps one accepted sample's feedforward value (NaN = none); a sample not after the newest kept one is ignored. */
    void noteFf(double tS, double ff) {
        if (ringT.length != RING) {
            ringT = new double[RING];
            ringV = new double[RING];
            ringHead = 0;
            ringSize = 0;
        }
        if (ringSize > 0 && !(tS > ringT[(ringHead + RING - 1) % RING])) return;
        ringT[ringHead] = tS;
        ringV[ringHead] = ff;
        ringHead = (ringHead + 1) % RING;
        if (ringSize < RING) ringSize++;
    }

    /** {lowest, highest, count} of the kept feedforward values in [fromS, toS]; NaN / 0 when none. */
    double[] ringRange(double fromS, double toS) {
        double lo = Double.NaN, hi = Double.NaN;
        int n = 0;
        for (int k = 0; k < ringSize; k++) {
            int i = (ringHead + RING - 1 - k) % RING;
            double t = ringT[i];
            if (t < fromS) break;
            if (t > toS || !Double.isFinite(ringV[i])) continue;
            lo = Double.isNaN(lo) ? ringV[i] : Math.min(lo, ringV[i]);
            hi = Double.isNaN(hi) ? ringV[i] : Math.max(hi, ringV[i]);
            n++;
        }
        return new double[] {lo, hi, n};
    }

    void clearRing() {
        ringT = new double[0];
        ringV = new double[0];
        ringHead = 0;
        ringSize = 0;
    }
}
