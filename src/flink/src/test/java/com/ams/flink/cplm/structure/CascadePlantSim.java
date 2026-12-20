package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Deque;
import java.util.List;
import java.util.Random;

/**
 * CHG-274 / CHG-275 test support: the lab test plant's cascade (scripts/sim/looptypes, LT_TIC10101 -> LT_FIC10102) in Java,
 * so the scenarios the lab ran on 18 Dec 2026 are unit tests. Same blocks and numbers as lt_models.py / lt_plant.py: all in
 * % of span, 0.25 s scan, CENTUM velocity PI (proportional band, integral time), first order plus dead time processes,
 * Ornstein-Uhlenbeck load, transmitter noise 0.12 %, valve lag 1.5 s with the two-parameter stick-slip model (band S, jump
 * J). Published every 5 s in engineering units: master 0-150 degC, slave 0-200 m3/h, outputs and VP in %.
 * Deterministic (seeded); the Java random numbers differ from Python's, the behaviour does not.
 */
final class CascadePlantSim {
    static final double DT = 0.25;
    static final long GRID_MS = 5_000L;

    /** Scenario knobs (the lab scenario's events applied from the start). */
    static final class Settings {
        double masterPb = 25, masterTi = 100;         // LT_TIC10101 Pid(25, 100, direct)
        double masterTau = 90, masterDead = 10;       // Fopdt(-0.4, 90, 10, 80, 58.3)
        double slavePb = 150, slaveTi = 5;            // LT_FIC10102 Pid(150, 5)
        double stickBand = 0, jump = 0;               // slave valve stick-slip (0 = healthy)
        double capacity = 1.0;                        // slave valve capacity (supply)
        boolean publishVp = true;
        long seed = 260;
        /** CHG-441: master set-point steps (servo test) from spStepFromS, every spStepEveryS: 92, 85, 92, ... degC (0 = none). */
        double spStepEveryS = 0, spStepFromS = 0;
    }

    static final class DeadTime {
        final double deadS;
        final Deque<double[]> hist = new ArrayDeque<>();
        double t;

        DeadTime(double deadS, double value) {
            this.deadS = deadS;
            hist.add(new double[]{-1e9, value});
        }

        double push(double dt, double value) {
            t += dt;
            hist.addLast(new double[]{t, value});
            double cutoff = t - deadS;
            while (hist.size() > 1 && secondTime() <= cutoff) hist.pollFirst();
            return hist.peekFirst()[1];
        }

        private double secondTime() {
            java.util.Iterator<double[]> it = hist.iterator();
            it.next();
            return it.next()[0];
        }
    }

    static final class Fopdt {
        final double k, tau, base;
        final DeadTime delay;
        double y;

        Fopdt(double k, double tau, double dead, double base, double u0) {
            this.k = k;
            this.tau = tau;
            this.base = base;
            this.delay = new DeadTime(dead, u0);
            this.y = base + k * u0;
        }

        double step(double dt, double u, double d) {
            double ud = delay.push(dt, u);
            y += (base + k * ud + d - y) * Math.min(1.0, dt / tau);
            y = clamp(y, -5, 105);
            return y;
        }
    }

    static final class Valve {
        double tau, position, held, stickBand, jump, capacity = 1.0;

        Valve(double tau, double position) {
            this.tau = tau;
            this.position = position;
            this.held = position;
        }

        double step(double dt, double demand) {
            demand = clamp(demand, 0, 100);
            if (stickBand > 0 && jump > 0) {
                double gap = demand - held;
                if (Math.abs(gap) > stickBand) {
                    double lag = stickBand - Math.min(jump, stickBand);
                    held = clamp(demand - (gap > 0 ? lag : -lag), 0, 100);
                }
            } else {
                held = demand;
            }
            position += (held - position) * Math.min(1.0, dt / tau);
            return position;
        }
    }

    static final class Pid {
        double pb, ti;
        final boolean direct;
        Double e1;

        Pid(double pb, double ti, boolean direct) {
            this.pb = pb;
            this.ti = ti;
            this.direct = direct;
        }

        double step(double dt, double sp, double pv, double mv) {
            double e = direct ? pv - sp : sp - pv;
            if (e1 == null) e1 = e;
            double dmv = 100.0 / pb * ((e - e1) + dt / ti * e);
            e1 = e;
            return clamp(mv + dmv, 0, 100);
        }
    }

    static final class Ou {
        final double sigma, tau;
        final Random rng;
        double x;

        Ou(double sigma, double tau, Random rng) {
            this.sigma = sigma;
            this.tau = tau;
            this.rng = rng;
        }

        double step(double dt) {
            double a = Math.min(1.0, dt / tau);
            x += -a * x + sigma * Math.sqrt(2.0 * a) * rng.nextGaussian();
            return x;
        }
    }

    /** The two loops' samples, in time order. */
    static final class Pair {
        final List<CplmNormalizedSample> master = new ArrayList<>(), slave = new ArrayList<>();
    }

    /** Both loops' samples over {@code seconds} after a 900 s settle; one sample per loop every 5 s. */
    static Pair run(Settings st, long startMs, double seconds) {
        Random rng = new Random(st.seed);
        Fopdt pm = new Fopdt(-0.4, st.masterTau, st.masterDead, 80.0, 58.3);
        Fopdt ps = new Fopdt(0.95, 3.0, 1.0, 0.0, 61.0);
        Ou dm = new Ou(1.5, 300, new Random(rng.nextLong())), ds = new Ou(0.8, 40, new Random(rng.nextLong()));
        Random noiseM = new Random(rng.nextLong()), noiseS = new Random(rng.nextLong());
        Pid cm = new Pid(25, 100, true), cs = new Pid(st.slavePb, st.slaveTi, false);
        Valve v = new Valve(1.5, 50.0);
        double mSp = (85.0 - 0) / 150.0 * 100.0, mPv = pm.y, mOp = 50, sPv = ps.y, sOp = v.position;
        Pair out = new Pair();
        long settleSteps = Math.round(900 / DT), total = settleSteps + Math.round(seconds / DT);
        long every = Math.round(GRID_MS / 1000.0 / DT);
        for (long k = 0; k < total; k++) {
            if (k == settleSteps) {                                  // the scenario starts after the settle
                cm.pb = st.masterPb;
                cm.ti = st.masterTi;
                v.stickBand = st.stickBand;
                v.jump = st.jump;
                v.capacity = st.capacity;
            }
            if (st.spStepEveryS > 0 && k >= settleSteps && (k - settleSteps) * DT >= st.spStepFromS) {
                long step = (long) (((k - settleSteps) * DT - st.spStepFromS) / st.spStepEveryS);
                mSp = (step % 2 == 0 ? 92.0 : 85.0) / 150.0 * 100.0;
            }
            double d1 = dm.step(DT), d2 = ds.step(DT);
            mOp = cm.step(DT, mSp, mPv, mOp);                         // master in AUT
            double sSp = mOp;                                         // slave in CAS: SP % = master OP %
            sOp = cs.step(DT, sSp, sPv, sOp);
            v.step(DT, sOp);
            double flow = ps.step(DT, v.position * v.capacity, d2);
            sPv = clamp(flow + noiseS.nextGaussian() * 0.12, -5, 105);
            mPv = clamp(pm.step(DT, flow, d1) + noiseM.nextGaussian() * 0.12, -5, 105);
            if (k < settleSteps || (k - settleSteps + 1) % every != 0) continue;
            long ts = startMs + (k - settleSteps + 1) / every * GRID_MS;
            CplmNormalizedSample s = PairEvaluatorTest.sample(PairEvaluatorTest.S, ts, "CAS", 2.0 * sSp, 2.0 * sPv, sOp, cs.ti);
            if (st.publishVp) s.vp = v.position;
            out.slave.add(s);
            out.master.add(PairEvaluatorTest.sample(PairEvaluatorTest.M, ts + 100, "AUT", 1.5 * mSp, 1.5 * mPv, mOp, cm.ti));
        }
        return out;
    }

    static double clamp(double x, double lo, double hi) {
        return x < lo ? lo : x > hi ? hi : x;
    }
}
