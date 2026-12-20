package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.structure.RoleDefaults;

import java.io.Serializable;
import java.util.Arrays;

/**
 * CHG-290 (loop types Phase 3): the cascade partner's recent samples on this loop's key - the copies the response job's
 * partner fan-out delivers ({@link CascadePartnerFanout}). Only the instant, the mode and the set point are kept, for the
 * newest {@link #CAPACITY} samples no older than {@link #HORIZON_MS} behind the newest: enough to pair each own sample with
 * the partner's newest sample at or before it, no older than the Phase 2 partner age limit (30 s), as the Long job's
 * {@code PairTimeline} pairs them.
 *
 * Keyed state of the Response job (new in Phase 3): a Flink POJO (public no-arg constructor, public fields, arrays of
 * primitives and strings), so it never falls back to Kryo and later fields can be added by POJO schema evolution.
 */
public class PartnerTrack implements Serializable {
    private static final long serialVersionUID = 1L;
    static final int CAPACITY = 64;
    static final long HORIZON_MS = 120_000L;

    /** The partner loop these samples are of; a sample of another loop restarts the track. */
    public String loopId;
    public long[] ts = new long[0];
    public String[] mode = new String[0];
    public double[] sp = new double[0];

    public PartnerTrack() {
    }

    /** Adds one partner sample (kept in time order; a duplicate instant replaces the older value). */
    public void add(CplmNormalizedSample s) {
        if (s == null || s.loopId == null) return;
        if (!s.loopId.equals(loopId)) {
            loopId = s.loopId;
            ts = new long[0];
            mode = new String[0];
            sp = new double[0];
        }
        int n = ts.length, at = n;
        while (at > 0 && ts[at - 1] > s.eventTsMs) at--;
        if (at > 0 && ts[at - 1] == s.eventTsMs) {
            mode[at - 1] = s.mode;
            sp[at - 1] = s.sp;
            return;
        }
        long[] t2 = new long[n + 1];
        String[] m2 = new String[n + 1];
        double[] s2 = new double[n + 1];
        System.arraycopy(ts, 0, t2, 0, at);
        System.arraycopy(mode, 0, m2, 0, at);
        System.arraycopy(sp, 0, s2, 0, at);
        t2[at] = s.eventTsMs;
        m2[at] = s.mode;
        s2[at] = s.sp;
        System.arraycopy(ts, at, t2, at + 1, n - at);
        System.arraycopy(mode, at, m2, at + 1, n - at);
        System.arraycopy(sp, at, s2, at + 1, n - at);
        ts = t2;
        mode = m2;
        sp = s2;
        trim();
    }

    private void trim() {
        int n = ts.length;
        long newest = ts[n - 1];
        int from = Math.max(0, n - CAPACITY);
        while (from < n - 1 && newest - ts[from] > HORIZON_MS) from++;
        if (from == 0) return;
        ts = Arrays.copyOfRange(ts, from, n);
        mode = Arrays.copyOfRange(mode, from, n);
        sp = Arrays.copyOfRange(sp, from, n);
    }

    /** The index of the partner's newest sample at or before {@code tMs}, no older than the partner age limit; -1 = none. */
    int indexAt(String partnerLoopId, long tMs) {
        return indexAt(partnerLoopId, tMs, (long) (RoleDefaults.PARTNER_MAX_AGE_S * 1000));
    }

    /** The index of the partner's newest sample at or before {@code tMs}, no older than {@code maxAgeMs}; -1 = none. */
    private int indexAt(String partnerLoopId, long tMs, long maxAgeMs) {
        if (partnerLoopId == null || !partnerLoopId.equals(loopId)) return -1;
        int found = -1;
        for (int i = ts.length - 1; i >= 0; i--) {
            if (ts[i] <= tMs) {
                found = i;
                break;
            }
        }
        if (found < 0 || tMs - ts[found] > maxAgeMs) return -1;
        return found;
    }

    /** The partner's mode at {@code tMs} (see {@link #indexAt}); null when none is young enough. */
    public String modeAt(String partnerLoopId, long tMs) {
        int i = indexAt(partnerLoopId, tMs);
        return i < 0 ? null : mode[i];
    }

    /**
     * CHG-447: the partner's last known mode at {@code tMs} - its newest kept sample at or before it, whatever its age (the
     * track keeps the newest {@link #HORIZON_MS}); null when the track holds none at or before it. Only for an event that is
     * already open ({@link CascadeResponseStep}): a missing or late partner sample is not evidence that the cascade changed.
     */
    public String lastModeAt(String partnerLoopId, long tMs) {
        int i = indexAt(partnerLoopId, tMs, Long.MAX_VALUE);
        return i < 0 ? null : mode[i];
    }
}
