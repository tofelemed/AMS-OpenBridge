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
 * on its own, the slave's valve position against its output, the slave's valve shape while it controls, each
 * loop's measurement validity; CHG-275: the slave's limit time while the master swings, see {@link MasterSwing}).
 *
 * Everything is computed from the two loops' samples, the structure's scales and each loop's CLASS-DEFAULT profile
 * (CplmDynamicsParameterSetSupport.resolveDefault from the loop id, type and asset the samples carry) - never from the
 * profile only one side holds - so the master's and the slave's windows produce identical figures.
 *
 * <p>SME review R02 (workstream A): the cycle period, lag, master swing and slave shape read one eligible homogeneous
 * segment ({@link PairEligibility}, H9 CHG-397) and the follow check only eligible instants; the speed ratio carries its
 * method and authority ({@link SpeedEvidence}, M1 CHG-394); the follow check uses a qualified reference model's residual
 * when one exists ({@link ReferenceResponse}, M2 CHG-395); the link check applies the declared transforms (L2 CHG-398).
 * The valve-position check {@link #vp} allows for positioner lag through {@link BranchMap#outsideWithLag} (R02 L3, CHG-402:
 * {@code vp_lag_tolerance_s}, default 3 s) - the one lag implementation (CHG-418 removed the unused 10 s helper).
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
        /** R02 M1 (CHG-394): the inner and outer models' states (VALIDATED / CANDIDATE); null = not sent (quality UNKNOWN). */
        public String modelInnerState, modelOuterState;
        /**
         * R02 L2 (CHG-398): the link's declared transforms, in engineering units of the slave SP - a bias added to the scaled
         * master output and a rate limit (EU/s) on the working set point. Null = not declared: no transform (the pending case).
         */
        public Double linkBias, linkRateLimit;
        /** R02 M2 (CHG-395): a qualified inner reference-response model; null = none (pending D14, the follow check uses SP - PV). */
        public ReferenceResponse innerReference;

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
        a.supervisorySpShare = t.share(CascadeState.SUPERVISORY_SP);                        // R02 H5
        a.unmappedModes = t.unmappedModes.toArray(new String[0]);
        a.unexpectedMasterModeShare = t.unexpectedMasterModeShare;
        a.spQuietShare = t.spQuietShare();
        a.masterBadShare = badShare(t.master);
        a.slaveBadShare = badShare(t.slave);

        List<Integer> closed = new ArrayList<>();
        int controlling = 0;
        for (int i = 0; i < t.size(); i++) {
            if (t.state[i] == CascadeState.CLOSED) closed.add(i);
            if (t.state[i] == CascadeState.CLOSED || t.spQuiet[i]) controlling++;
        }
        // CHG-274: the slave's valve shape is judged while it controls - closed (its SP moves with the master, as usual for
        // an inner flow loop) or on a quiet SP; the SP-quiet mask alone never held for a closed cascade (lab: 0.7 %)
        a.slaveValveMaskShare = t.size() == 0 ? 0 : (double) controlling / t.size();
        double tsSec = SignalMath.inferSamplePeriodSec(t.slave);
        PairEligibility el = PairEligibility.of(t);                                         // R02 H9
        el.fill(a);
        link(a, t, sc, closed);
        speedRatio(a, t, sc, el);
        int[] cycleRun = MasterSpSteady.cycleRun(t, el);                                    // CHG-441: no servo moves
        cycles(a, t, masterDefault, slaveDefault, tsSec, el, cycleRun);
        // CHG-275: while the master swings, the slave's limit time is the master's (tuning), and so is its follow error (its
        // SP moves faster and further than a follow band can judge): the slave's own evidence (rule 5) reads the rest
        boolean[] swing = MasterSwing.swinging(a, t, sc, closed, slaveDefault,
                cycleRun == null ? java.util.Collections.<CplmNormalizedSample>emptyList() : el.masterWithin(cycleRun));
        limited(a, t, sc, closed, swing);
        List<Integer> eligible = new ArrayList<>();
        for (int i = 0; i < t.size(); i++) if (el.eligible[i]) eligible.add(i);
        follow(a, t, sc, eligible, tsSec, swing, el);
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

    /**
     * Slave SP against the scaled master output while closed (the modes decide the state; this only checks the link).
     * R02 L2 (CHG-398, E01, T06): the expected working SP applies the declared transforms first - the bias, then the rate
     * limit from the previous expected working SP (each closed run starts from the observed SP) - so a rate-limited link
     * that works as configured has no residual; with no declared transform the comparison is the plain scaled output, as
     * before. A residual above the tolerance is an UNEXPLAINED_DEMAND_MISMATCH, never a confirmed scaling fault.
     */
    static void link(PairAssessment a, PairTimeline t, Scale sc, List<Integer> closed) {
        double span = sc.slaveSpan();
        if (!Double.isFinite(span)) return;                       // no declared slave range: the link cannot be checked
        int counted = 0, off = 0;
        double tol = RoleDefaults.LINK_TOLERANCE_PCT_OF_SPAN / 100.0 * span;
        double working = Double.NaN;
        int prev = -2;
        for (int i : closed) {
            CplmNormalizedSample m = t.masterAt[i];
            if (m == null) {
                prev = -2;
                continue;
            }
            double expected = expectedWorkingSp(sc, span, m.op, prev == i - 1 ? working : t.slave.get(i).sp,
                    prev == i - 1 ? (t.ts[i] - t.ts[i - 1]) / 1000.0 : Double.NaN);
            working = expected;
            prev = i;
            counted++;
            if (Math.abs(t.slave.get(i).sp - expected) > tol) off++;
        }
        if (counted < RoleDefaults.MIN_PAIR_SAMPLES) return;
        a.linkMismatchShare = (double) off / counted;
        a.linkState = a.linkMismatchShare > RoleDefaults.LINK_MISMATCH_MAX_SHARE ? "UNEXPLAINED_DEMAND_MISMATCH" : "OK";
    }

    /**
     * The working SP the declared link transforms give for a master output: scaled, plus the bias, then limited to the rate
     * limit from {@code previous} over {@code dtS} (no limit when either is unknown or no rate limit is declared).
     */
    static double expectedWorkingSp(Scale sc, double span, double masterOp, double previous, double dtS) {
        double raw = sc.slaveSpLow + pct(masterOp, sc.masterOpLow, sc.masterOpHigh) / 100.0 * span
                + (sc.linkBias == null ? 0 : sc.linkBias);
        if (sc.linkRateLimit == null || !(sc.linkRateLimit > 0) || !Double.isFinite(previous) || !(dtS > 0)) return raw;
        double step = sc.linkRateLimit * dtS;
        return Math.max(previous - step, Math.min(previous + step, raw));
    }

    /**
     * The slave follows its SP: the share of eligible instants (R02 H9: closed with valid inputs) outside the band. R02 M2
     * (CHG-395): with a qualified inner reference model the state reads the model residual (PV - predicted PV, each
     * eligible segment predicted from its own first PV); the service error share is kept in followOutsideShare either way.
     * The lag reads one eligible segment, never pieces glued together.
     */
    static void follow(PairAssessment a, PairTimeline t, Scale sc, List<Integer> eligible, double tsSec, boolean[] swing,
                       PairEligibility el) {
        a.followBasis = "SERVICE_ERROR";
        if (!(t.slaveSpan > 0) || eligible.size() < RoleDefaults.MIN_PAIR_SAMPLES) return;
        double band = RoleDefaults.FOLLOW_BAND_PCT_OF_SPAN / 100.0 * t.slaveSpan;
        double[] residual = sc == null || sc.innerReference == null ? null : modelResidual(t, sc.innerReference, el);
        int out = 0, calm = 0, calmOut = 0, modelOut = 0;
        for (int i : eligible) {
            boolean outside = Math.abs(t.slave.get(i).sp - t.slave.get(i).pv) > band;
            if (outside) out++;
            boolean judged = residual == null ? outside : Math.abs(residual[i]) > band;
            if (judged) modelOut++;
            if (swing[i]) continue;                                   // CHG-275: the master's swing, not the slave's following
            calm++;
            if (judged) calmOut++;
        }
        if (calm >= RoleDefaults.MIN_PAIR_SAMPLES) a.followOutsideCalmShare = (double) calmOut / calm;
        a.followOutsideShare = (double) out / eligible.size();
        double judgedShare = a.followOutsideShare;
        if (residual != null) {
            a.followBasis = "MODEL_RESIDUAL";
            a.followModelResidualShare = judgedShare = (double) modelOut / eligible.size();
        }
        a.followState = judgedShare > RoleDefaults.FOLLOW_OUTSIDE_MAX_SHARE ? "NOT_FOLLOWING" : "FOLLOWS";
        int[] seg = el.longest;
        if (tsSec > 0 && seg != null) {
            int n = seg[1] - seg[0];
            double[] sp = new double[n], pv = new double[n];
            for (int k = 0; k < n; k++) {
                sp[k] = t.slave.get(seg[0] + k).sp;
                pv[k] = t.slave.get(seg[0] + k).pv;
            }
            PairSignals.Lag lag = PairSignals.bestLag(sp, pv, (int) (RoleDefaults.FOLLOW_MAX_LAG_S / tsSec));
            if (lag != null && lag.correlation >= RoleDefaults.WHO_LEADS_MIN_XCORR) a.followLagS = lag.lagSamples * tsSec;
        }
    }

    /** PV - predicted PV per instant (NaN outside the eligible segments); each segment is predicted from its own first PV. */
    static double[] modelResidual(PairTimeline t, ReferenceResponse model, PairEligibility el) {
        double[] r = new double[t.size()], sp = new double[t.size()];
        java.util.Arrays.fill(r, Double.NaN);
        for (int i = 0; i < t.size(); i++) sp[i] = t.slave.get(i).sp;
        for (int[] seg : el.segments) {
            double[] pred = model.predict(t.ts, sp, seg[0], seg[1], t.slave.get(seg[0]).pv);
            for (int i = seg[0]; i < seg[1]; i++) r[i] = t.slave.get(i).pv - pred[i - seg[0]];
        }
        return r;
    }

    /**
     * The share of closed instants at a limit (slave output, or master output = slave SP, within the tolerance of a range
     * end). CHG-275: "slave limited" (cause rule 5) counts only the limit time while the master is NOT swinging; the
     * rest is {@link PairAssessment#slaveLimitedSwingShare} and goes to master tuning (rule 7). With no master swing the
     * figures are the Phase 2 ones.
     */
    static void limited(PairAssessment a, PairTimeline t, Scale sc, List<Integer> closed, boolean[] swing) {
        if (closed.size() < RoleDefaults.MIN_PAIR_SAMPLES) return;
        int at = 0, atSwing = 0;
        for (int i : closed) {
            if (!atLimit(t, sc, i)) continue;
            at++;
            if (swing[i]) atSwing++;
        }
        int swinging = 0;
        for (int i : closed) if (swing[i]) swinging++;
        a.masterSwingShare = (double) swinging / closed.size();
        a.slaveLimitedShare = (double) at / closed.size();
        a.slaveLimitedSwingShare = (double) atSwing / closed.size();
        a.slaveLimited = (double) (at - atSwing) / closed.size() >= RoleDefaults.SLAVE_LIMITED_MIN_SHARE;
    }

    /** The slave output, or the master output (= the slave SP), within {@link RoleDefaults#LIMIT_TOLERANCE_PP} of a range end. */
    static boolean atLimit(PairTimeline t, Scale sc, int i) {
        double tol = RoleDefaults.LIMIT_TOLERANCE_PP;
        double s = pct(t.slave.get(i).op, sc.slaveOpLow, sc.slaveOpHigh);
        boolean lim = s <= tol || s >= 100 - tol;
        CplmNormalizedSample m = t.masterAt[i];
        if (m != null) {
            double mp = pct(m.op, sc.masterOpLow, sc.masterOpHigh);
            lim |= mp <= tol || mp >= 100 - tol;
        }
        return lim;
    }

    /**
     * CHG-294 (loop types Phase 3, item 3.4): the speed ratio of the two identified models (the Response job's pair record,
     * delivered on the envelope) when it is resolved - basis MODEL; otherwise (no pair record yet, or the models could not
     * resolve it: samples too slow, inner model missing) the Phase 2 proxy, master integral time / slave integral time
     * (CENTUM I on the samples), basis INTEGRAL_TIME, with the model's state and reason kept next to it.
     * R02 M1 (CHG-394): each carries its method, authority and model quality ({@link SpeedEvidence}); the proxy reads the
     * integral times of the eligible instants only (R02 H9; the whole window when it is all eligible), and a missing, zero,
     * disabled or unit-ambiguous Ti makes it UNAVAILABLE, not a fault.
     */
    static void speedRatio(PairAssessment a, PairTimeline t, Scale sc, PairEligibility el) {
        if (sc != null && sc.modelSpeedRatioState != null) {
            a.speedRatioModelState = sc.modelSpeedRatioState;
            a.speedRatioModelReason = sc.modelSpeedRatioReason;
            if (!"NOT_RESOLVABLE".equals(sc.modelSpeedRatioState) && sc.modelSpeedRatio != null && sc.modelSpeedRatio > 0) {
                SpeedEvidence.model(a, sc.modelSpeedRatio, sc.modelInnerState, sc.modelOuterState);
                return;
            }
        }
        boolean all = true;
        for (boolean b : el.eligible) all &= b;
        if (all) {
            SpeedEvidence.tiProxy(a, t.master, t.slave);
            return;
        }
        List<CplmNormalizedSample> m = new ArrayList<>(), s = new ArrayList<>();
        for (int i = 0; i < t.size(); i++) {
            if (!el.eligible[i]) continue;
            s.add(t.slave.get(i));
            m.add(t.masterAt[i]);
        }
        if (s.isEmpty()) {
            SpeedEvidence.unavailable(a, "NO_ELIGIBLE_TIME");
            return;
        }
        SpeedEvidence.tiProxy(a, m, s);
    }

    /**
     * Each loop's cycle period and who leads. R02 H9 (CHG-397): on the longest eligible segment only (closed, valid inputs;
     * the whole window when it is all eligible, exactly as before) - never separate pieces glued into one waveform; no
     * eligible segment = no period. Cause rule 4's stretch (slave in AUT on a quiet SP) is a homogeneous run of valid slave
     * samples. CHG-441: {@code seg} is that segment's longest run with the master set point steady ({@link MasterSpSteady}) -
     * the segment itself when the set point never moves - so set-point steps never read as a cycle of either loop.
     */
    static void cycles(PairAssessment a, PairTimeline t, CplmLoopDynamicsProfile md, CplmLoopDynamicsProfile sd, double tsSec,
                       PairEligibility el, int[] seg) {
        if (seg != null) {
            List<CplmNormalizedSample> ms = el.masterWithin(seg);
            List<CplmNormalizedSample> ss = el.whole(seg) ? t.slave : t.slave.subList(seg[0], seg[1]);
            a.masterPeriodS = PairSignals.cyclePeriodS(pvOf(ms), SignalMath.inferSamplePeriodSec(ms), md);
            a.slavePeriodS = PairSignals.cyclePeriodS(pvOf(ss), tsSec, sd);
        }
        if (seg != null && Double.isFinite(a.masterPeriodS) && Double.isFinite(a.slavePeriodS) && tsSec > 0) {
            int n = seg[1] - seg[0];
            double[] mpv = new double[n], spv = new double[n];
            for (int k = 0; k < n; k++) {
                int i = seg[0] + k;
                mpv[k] = t.masterAt[i] == null ? Double.NaN : t.masterAt[i].pv;
                spv[k] = t.slave.get(i).pv;
            }
            PairSignals.Lag lag = PairSignals.bestLag(mpv, spv, (int) (RoleDefaults.FOLLOW_MAX_LAG_S / tsSec));
            if (lag != null && lag.correlation >= RoleDefaults.WHO_LEADS_MIN_XCORR && lag.lagSamples != 0) {
                a.whoLeads = lag.lagSamples > 0 ? "MASTER" : "SLAVE";
                a.whoLeadsLagS = Math.abs(lag.lagSamples) * tsSec;
            }
        }
        // cause rule 4: the longest stretch with the slave in AUT on a quiet SP, valid slave samples, no gap
        int[] open = el.longestRun(i -> t.state[i] == CascadeState.OPEN && t.spQuiet[i] && t.slave.get(i).isGoodQuality());
        if (open == null || open[1] - open[0] < 64) return;
        double[] run = new double[open[1] - open[0]];
        for (int k = 0; k < run.length; k++) run[k] = t.slave.get(open[0] + k).pv;
        a.slaveCyclesAlone = Double.isFinite(PairSignals.cyclePeriodS(run, tsSec, sd)) ? "TRUE" : "FALSE";
    }

    static double[] pvOf(List<CplmNormalizedSample> s) {
        double[] v = new double[s.size()];
        for (int i = 0; i < v.length; i++) v[i] = s.get(i).pv;
        return v;
    }

    /**
     * The slave's valve position against its command while closed (both in % of range; eligible VP only). R02 (CHG-401 /
     * CHG-402, H3 + L3): the command is the slave's own branch command when the slave is a split-range controller
     * ({@link BranchMap#vpCommand}, from the slave sample's own structure, so both windows agree) - never the whole output;
     * a split slave whose VP is not confirmed to a valve (D06, e.g. TIC10102) gets no VP check: VP_BRANCH_UNCONFIRMED. A
     * position within the band of any command of the last {@code vp_lag_tolerance_s} follows (positioner lag).
     */
    static void vp(PairAssessment a, PairTimeline t, Scale sc, List<Integer> closed, CplmLoopDynamicsProfile sd) {
        int n = t.slave.size(), counted = 0, off = 0, unmapped = 0;
        long[] ts = new long[n];
        double[] cmd = new double[n];
        for (int i = 0; i < n; i++) {
            CplmNormalizedSample s = t.slave.get(i);
            ts[i] = s.eventTsMs;
            cmd[i] = BranchMap.vpCommand(s.loopStructure, pct(s.op, sc.slaveOpLow, sc.slaveOpHigh));
        }
        long lag = BranchMap.lagMs();
        for (int i : closed) {
            CplmNormalizedSample s = t.slave.get(i);
            if (s.vp == null || !s.vpEligible(sd)) continue;
            if (!Double.isFinite(cmd[i]) && BranchMap.split(s.loopStructure) != null) { unmapped++; continue; }
            counted++;
            if (BranchMap.outsideWithLag(ts, cmd, i, s.vp, RoleDefaults.VP_MISMATCH_PP, lag)) off++;
        }
        if (counted < RoleDefaults.MIN_PAIR_SAMPLES) {
            if (unmapped > 0) a.slaveVpState = "VP_BRANCH_UNCONFIRMED";
            return;
        }
        a.slaveVpMismatchShare = (double) off / counted;
        a.slaveVpState = a.slaveVpMismatchShare >= RoleDefaults.VP_MISMATCH_MIN_SHARE ? "VP_NOT_FOLLOWING" : "VP_FOLLOWS";
    }

    /**
     * Rule 3's shape evidence, on demand (it runs a whole standalone evaluation): only when the slave controlled for the
     * mask share - CHG-274: closed or on a quiet SP (before: SP quiet only, which a closed cascade never reaches) - the
     * slave's window judged as a standalone loop under its class-default profile selects a final-element family
     * (stiction / geometry) at a band (DETECTED or stronger).
     *
     * <p>R02 H6 (CHG-392, section 7, T09-T11): the shape is evaluated on one homogeneous run of valid slave samples while it
     * controls (R02 H9; the whole window when the run is all of it, exactly as before), and only the engine's stiction
     * multi-evidence (the stiction family selected with {@code stiction_qualified}: corners plus at least two non-geometry
     * evidences) is STICTION_QUALIFIED; any other final-element shape (geometry, an FFT / ACF feature, an unqualified
     * stiction score) is SHAPE_FOUND - a descriptive "valve suspected" feature that never names the pair cause by itself.
     * Returns true when either is found.
     */
    public static boolean slaveShape(PairAssessment a, PairTimeline t, CplmLoopDynamicsProfile sd, long start, long end, String kind) {
        if (RoleVerdict.valveMaskShare(a) < RoleDefaults.MASK_FULL_SHARE || t.slave.size() < RoleDefaults.MIN_PAIR_SAMPLES || sd == null) {
            a.slaveShapeState = "NOT_EVALUATED";
            return false;
        }
        PairEligibility el = PairEligibility.of(t);
        int[] run = el.longestRun(i -> (t.state[i] == CascadeState.CLOSED || t.spQuiet[i]) && t.slave.get(i).isGoodQuality());
        if (run == null || run[1] - run[0] < RoleDefaults.MIN_PAIR_SAMPLES) {
            a.slaveShapeState = "NOT_EVALUATED";
            return false;
        }
        CplmGateResult r = el.whole(run)
                ? CplmGateFusionEngine.fuseFromSamples(t.slave, start, end, kind, false, false, sd)
                : CplmGateFusionEngine.fuseFromSamples(t.slave.subList(run[0], run[1]), t.ts[run[0]], t.ts[run[1] - 1] + 1, kind,
                        false, false, sd);
        boolean valve = ("stiction".equals(r.selectedFamily) || "geometry".equals(r.selectedFamily))
                && java.util.Arrays.asList("DETECTED", "CLASSIFIED", "SUSPECTED", "CONFIRMED").contains(r.gate15Status);
        boolean qualified = valve && "stiction".equals(r.selectedFamily) && r.stictionQualified;
        a.slaveShapeState = qualified ? "STICTION_QUALIFIED" : valve ? "SHAPE_FOUND" : "NO_SHAPE";
        return valve;
    }
}
