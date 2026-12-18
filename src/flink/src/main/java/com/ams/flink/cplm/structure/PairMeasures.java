package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateFusionEngine;
import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.engine.SignalMath;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * CHG-268 (loop types Phase 2, item 2.5): the pair measures - cascade closed share, link check, slave follows, speed
 * ratio, slave limited, who leads - plus the evidence the cause rules read (each loop's cycle period, the slave cycling
 * on its own, the slave's valve position against its output, the slave's valve shape while its SP is quiet, each
 * loop's measurement validity).
 *
 * Everything is computed from the two loops' samples, the structure's scales and each loop's CLASS-DEFAULT profile
 * (CplmDynamicsParameterSetSupport.resolveDefault from the loop id, type and asset the samples carry) - never from the
 * profile only one side holds - so the master's and the slave's windows produce identical figures.
 */
public final class PairMeasures {

    /** The structure's declared scales (loop-types-centum-mode-logic.md 2.5: master output range = slave SP range). */
    public static final class Scale {
        public double slaveSpLow = Double.NaN, slaveSpHigh = Double.NaN;
        public double masterOpLow = 0, masterOpHigh = 100;
        public double slaveOpLow = 0, slaveOpHigh = 100;
        /** CHG-294: the cascade's model-based speed ratio from the envelope (null state = no pair record yet). */
        public Double modelSpeedRatio;
        public String modelSpeedRatioState, modelSpeedRatioReason;

        public double slaveSpan() {
            return Double.isFinite(slaveSpLow) && Double.isFinite(slaveSpHigh) && slaveSpHigh > slaveSpLow ? slaveSpHigh - slaveSpLow : Double.NaN;
        }
    }

    private PairMeasures() {
    }

    public static void measure(PairAssessment a, PairTimeline t, Scale sc, CplmLoopDynamicsProfile masterDefault,
                               CplmLoopDynamicsProfile slaveDefault, long start, long end, String windowKind) {
        a.samples = t.size();
        a.dominantState = t.dominant().name();
        a.closedShare = t.share(CascadeState.CLOSED);
        a.masterManualShare = t.share(CascadeState.MASTER_MANUAL);
        a.masterNotControllingShare = t.share(CascadeState.MASTER_NOT_CONTROLLING);
        a.openShare = t.share(CascadeState.OPEN);
        a.openSlaveManualShare = t.share(CascadeState.OPEN_SLAVE_MANUAL);
        a.primaryDirectShare = t.share(CascadeState.PRIMARY_DIRECT);
        a.slaveNotControllingShare = t.share(CascadeState.SLAVE_NOT_CONTROLLING);
        a.unknownShare = t.share(CascadeState.UNKNOWN);
        a.unexpectedMasterModeShare = t.unexpectedMasterModeShare;
        a.spQuietShare = t.spQuietShare();
        a.masterBadShare = badShare(t.master);
        a.slaveBadShare = badShare(t.slave);

        List<Integer> closed = new ArrayList<>();
        for (int i = 0; i < t.size(); i++) if (t.state[i] == CascadeState.CLOSED) closed.add(i);
        double tsSec = SignalMath.inferSamplePeriodSec(t.slave);
        link(a, t, sc, closed);
        follow(a, t, closed, tsSec);
        limited(a, t, sc, closed);
        speedRatio(a, t, sc);
        cycles(a, t, masterDefault, slaveDefault, tsSec);
        vp(a, t, sc, closed, slaveDefault);
        a.slaveShapeState = "NOT_EVALUATED";                      // evaluated on demand by the cause rules (rule 3)
    }

    static double pct(double v, double lo, double hi) {
        return hi > lo ? (v - lo) / (hi - lo) * 100.0 : v;
    }

    static double badShare(List<CplmNormalizedSample> s) {
        if (s.isEmpty()) return 0;
        int bad = 0;
        for (CplmNormalizedSample x : s) if (!x.isGoodQuality()) bad++;
        return (double) bad / s.size();
    }

    /** Slave SP against the scaled master output while closed (the modes decide the state; this only checks the link). */
    static void link(PairAssessment a, PairTimeline t, Scale sc, List<Integer> closed) {
        double span = sc.slaveSpan();
        if (!Double.isFinite(span)) return;                       // no declared slave range: the link cannot be checked
        int counted = 0, off = 0;
        double tol = RoleDefaults.LINK_TOLERANCE_PCT_OF_SPAN / 100.0 * span;
        for (int i : closed) {
            CplmNormalizedSample m = t.masterAt[i];
            if (m == null) continue;
            double expected = sc.slaveSpLow + pct(m.op, sc.masterOpLow, sc.masterOpHigh) / 100.0 * span;
            counted++;
            if (Math.abs(t.slave.get(i).sp - expected) > tol) off++;
        }
        if (counted < RoleDefaults.MIN_PAIR_SAMPLES) return;
        a.linkMismatchShare = (double) off / counted;
        a.linkState = a.linkMismatchShare > RoleDefaults.LINK_MISMATCH_MAX_SHARE ? "CHECK_LINK_OR_SCALING" : "OK";
    }

    static void follow(PairAssessment a, PairTimeline t, List<Integer> closed, double tsSec) {
        if (!(t.slaveSpan > 0) || closed.size() < RoleDefaults.MIN_PAIR_SAMPLES) return;
        double band = RoleDefaults.FOLLOW_BAND_PCT_OF_SPAN / 100.0 * t.slaveSpan;
        int out = 0;
        for (int i : closed) if (Math.abs(t.slave.get(i).sp - t.slave.get(i).pv) > band) out++;
        a.followOutsideShare = (double) out / closed.size();
        a.followState = a.followOutsideShare > RoleDefaults.FOLLOW_OUTSIDE_MAX_SHARE ? "NOT_FOLLOWING" : "FOLLOWS";
        if (tsSec > 0) {
            double[] sp = new double[t.size()], pv = new double[t.size()];
            for (int i = 0; i < t.size(); i++) {
                sp[i] = t.slave.get(i).sp;
                pv[i] = t.slave.get(i).pv;
            }
            PairSignals.Lag lag = PairSignals.bestLag(sp, pv, (int) (RoleDefaults.FOLLOW_MAX_LAG_S / tsSec));
            if (lag != null && lag.correlation >= RoleDefaults.WHO_LEADS_MIN_XCORR) a.followLagS = lag.lagSamples * tsSec;
        }
    }

    static void limited(PairAssessment a, PairTimeline t, Scale sc, List<Integer> closed) {
        if (closed.size() < RoleDefaults.MIN_PAIR_SAMPLES) return;
        double tol = RoleDefaults.LIMIT_TOLERANCE_PP;
        int at = 0;
        for (int i : closed) {
            double s = pct(t.slave.get(i).op, sc.slaveOpLow, sc.slaveOpHigh);
            boolean lim = s <= tol || s >= 100 - tol;
            CplmNormalizedSample m = t.masterAt[i];
            if (m != null) {
                double mp = pct(m.op, sc.masterOpLow, sc.masterOpHigh);
                lim |= mp <= tol || mp >= 100 - tol;
            }
            if (lim) at++;
        }
        a.slaveLimitedShare = (double) at / closed.size();
        a.slaveLimited = a.slaveLimitedShare >= RoleDefaults.SLAVE_LIMITED_MIN_SHARE;
    }

    /**
     * CHG-294 (loop types Phase 3, item 3.4): the speed ratio of the two identified models (the Response job's pair record,
     * delivered on the envelope) when it is resolved - basis MODEL; otherwise (no pair record yet, or the models could not
     * resolve it: samples too slow, inner model missing) the Phase 2 proxy, master integral time / slave integral time
     * (CENTUM I on the samples), basis INTEGRAL_TIME, with the model's state and reason kept next to it.
     */
    static void speedRatio(PairAssessment a, PairTimeline t, Scale sc) {
        if (sc != null && sc.modelSpeedRatioState != null) {
            a.speedRatioModelState = sc.modelSpeedRatioState;
            a.speedRatioModelReason = sc.modelSpeedRatioReason;
            if (!"NOT_RESOLVABLE".equals(sc.modelSpeedRatioState) && sc.modelSpeedRatio != null && sc.modelSpeedRatio > 0) {
                a.speedRatio = sc.modelSpeedRatio;
                a.speedRatioState = a.speedRatio <= RoleDefaults.SPEED_RATIO_POOR_MAX ? "POOR"
                        : a.speedRatio >= RoleDefaults.SPEED_RATIO_GOOD ? "GOOD" : "ACCEPTABLE";
                a.speedRatioBasis = "MODEL";
                return;
            }
        }
        double mi = medianIntegral(t.master), si = medianIntegral(t.slave);
        if (!(mi > 0) || !(si > 0)) return;
        a.speedRatio = mi / si;
        a.speedRatioState = a.speedRatio <= RoleDefaults.SPEED_RATIO_POOR_MAX ? "POOR"
                : a.speedRatio >= RoleDefaults.SPEED_RATIO_GOOD ? "GOOD" : "ACCEPTABLE";
    }

    static double medianIntegral(List<CplmNormalizedSample> s) {
        List<Double> v = new ArrayList<>();
        for (CplmNormalizedSample x : s) if (x.i != null && x.i > 0) v.add(x.i);
        if (v.isEmpty()) return Double.NaN;
        Collections.sort(v);
        return v.get(v.size() / 2);
    }

    static void cycles(PairAssessment a, PairTimeline t, CplmLoopDynamicsProfile md, CplmLoopDynamicsProfile sd, double tsSec) {
        a.masterPeriodS = PairSignals.cyclePeriodS(pvOf(t.master), SignalMath.inferSamplePeriodSec(t.master), md);
        a.slavePeriodS = PairSignals.cyclePeriodS(pvOf(t.slave), tsSec, sd);
        if (Double.isFinite(a.masterPeriodS) && Double.isFinite(a.slavePeriodS) && tsSec > 0) {
            double[] mpv = new double[t.size()], spv = new double[t.size()];
            for (int i = 0; i < t.size(); i++) {
                mpv[i] = t.masterAt[i] == null ? Double.NaN : t.masterAt[i].pv;
                spv[i] = t.slave.get(i).pv;
            }
            PairSignals.Lag lag = PairSignals.bestLag(mpv, spv, (int) (RoleDefaults.FOLLOW_MAX_LAG_S / tsSec));
            if (lag != null && lag.correlation >= RoleDefaults.WHO_LEADS_MIN_XCORR && lag.lagSamples != 0) {
                a.whoLeads = lag.lagSamples > 0 ? "MASTER" : "SLAVE";
                a.whoLeadsLagS = Math.abs(lag.lagSamples) * tsSec;
            }
        }
        // cause rule 4: the longest stretch with the slave in AUT on a quiet SP
        int bestFrom = -1, bestLen = 0, from = -1;
        for (int i = 0; i <= t.size(); i++) {
            boolean in = i < t.size() && t.state[i] == CascadeState.OPEN && t.spQuiet[i];
            if (in && from < 0) from = i;
            if (!in && from >= 0) {
                if (i - from > bestLen) {
                    bestLen = i - from;
                    bestFrom = from;
                }
                from = -1;
            }
        }
        if (bestLen < 64) return;
        double[] seg = new double[bestLen];
        for (int k = 0; k < bestLen; k++) seg[k] = t.slave.get(bestFrom + k).pv;
        a.slaveCyclesAlone = Double.isFinite(PairSignals.cyclePeriodS(seg, tsSec, sd)) ? "TRUE" : "FALSE";
    }

    static double[] pvOf(List<CplmNormalizedSample> s) {
        double[] v = new double[s.size()];
        for (int i = 0; i < v.length; i++) v[i] = s.get(i).pv;
        return v;
    }

    /** The slave's valve position against its output while closed (both in % of range; eligible VP only). */
    static void vp(PairAssessment a, PairTimeline t, Scale sc, List<Integer> closed, CplmLoopDynamicsProfile sd) {
        int counted = 0, off = 0;
        for (int i : closed) {
            CplmNormalizedSample s = t.slave.get(i);
            if (s.vp == null || !s.vpEligible(sd)) continue;
            counted++;
            if (Math.abs(s.vp - pct(s.op, sc.slaveOpLow, sc.slaveOpHigh)) > RoleDefaults.VP_MISMATCH_PP) off++;
        }
        if (counted < RoleDefaults.MIN_PAIR_SAMPLES) return;
        a.slaveVpMismatchShare = (double) off / counted;
        a.slaveVpState = a.slaveVpMismatchShare >= RoleDefaults.VP_MISMATCH_MIN_SHARE ? "VP_NOT_FOLLOWING" : "VP_FOLLOWS";
    }

    /**
     * Rule 3's shape evidence, on demand (it runs a whole standalone evaluation): only when the slave's SP was quiet for
     * the mask share - the slave's window judged as a standalone loop under its class-default profile selects a
     * final-element family (stiction / geometry) at a band (DETECTED or stronger).
     */
    public static boolean slaveShape(PairAssessment a, PairTimeline t, CplmLoopDynamicsProfile sd, long start, long end, String kind) {
        if (a.spQuietShare < RoleDefaults.MASK_FULL_SHARE || t.slave.size() < RoleDefaults.MIN_PAIR_SAMPLES || sd == null) {
            a.slaveShapeState = "NOT_EVALUATED";
            return false;
        }
        CplmGateResult r = CplmGateFusionEngine.fuseFromSamples(t.slave, start, end, kind, false, false, sd);
        boolean valve = ("stiction".equals(r.selectedFamily) || "geometry".equals(r.selectedFamily))
                && java.util.Arrays.asList("DETECTED", "CLASSIFIED", "SUSPECTED", "CONFIRMED").contains(r.gate15Status);
        a.slaveShapeState = valve ? "SHAPE_FOUND" : "NO_SHAPE";
        return valve;
    }
}
