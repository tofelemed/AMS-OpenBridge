package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.List;
import java.util.function.DoubleFunction;
import java.util.function.DoubleUnaryOperator;

/**
 * Loop types Phase 3 test support (CHG-290..CHG-296): deterministic PI loops on first-order-plus-dead-time processes,
 * Euler on a 1 s grid. {@link #standalone} is one flow loop with set-point steps, an output test in manual and a manual
 * interlude; {@link #cascade} is a temperature master whose output is the set point of a flow slave (CENTUM wiring: the
 * master output range = the slave SP range = the slave PV range, all 0-100 here), with each loop's mode given per second.
 */
final class LoopSim {
    static final long T0_MS = 1_797_000_000_000L;              // 2026-12-10, a fixed instant

    private LoopSim() {
    }

    /** The FOPDT process plus its PI controller (ideal form, OP clamped to 0-100). */
    static final class Pi {
        final double k, tauS, thetaS, kc, tiS;
        double y, u, integral;
        final double[] delay;
        int head;

        Pi(double k, double tauS, double thetaS, double kc, double tiS, double y0) {
            this.k = k; this.tauS = tauS; this.thetaS = thetaS; this.kc = kc; this.tiS = tiS;
            this.y = y0;
            this.u = y0 / k;
            this.integral = u;
            this.delay = new double[Math.max(1, (int) Math.round(thetaS)) + 1];
            java.util.Arrays.fill(delay, u);
        }

        /** One second: the controller (auto: PI on sp, manual: hold or the given output), then the process. */
        void step(double sp, boolean auto, double manualOp) {
            if (auto) {
                double e = sp - y;
                integral += kc * e / tiS;
                integral = Math.max(0, Math.min(100, integral));
                u = Math.max(0, Math.min(100, kc * e + integral));
            } else {
                if (!Double.isNaN(manualOp)) u = manualOp;
                integral = u;
            }
            delay[head] = u;
            head = (head + 1) % delay.length;
            double delayed = delay[head];
            y += (k * delayed - y) / tauS;
        }
    }

    static CplmNormalizedSample sample(String loopId, String type, long tMs, double pv, double sp, double op, String mode) {
        CplmNormalizedSample x = new CplmNormalizedSample();
        x.loopId = loopId;
        x.loopType = type;
        x.site = "hdpe";
        x.eventTsMs = tMs;
        x.ingestTsMs = tMs + 200;
        x.pv = pv;
        x.sp = sp;
        x.op = op;
        x.mode = mode;
        x.quality = "GOOD";
        return x;
    }

    /**
     * One standalone flow loop over {@code seconds}: SP 50 / 55 every 30 min from minute 10, MAN from 95 to 100 min with an
     * output step (an input test), back to AUT after. Deterministic: the same list on every call.
     */
    static List<CplmNormalizedSample> standalone(String loopId, int seconds) {
        Pi p = new Pi(1.0, 25, 4, 0.8, 30, 50);
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (int t = 0; t < seconds; t++) {
            double sp = t < 600 ? 50 : ((t - 600) / 1800) % 2 == 0 ? 55 : 50;
            boolean man = t >= 5700 && t < 6000;
            p.step(sp, !man, man ? (t < 5760 ? p.u : 58) : Double.NaN);
            out.add(sample(loopId, "FIC", T0_MS + t * 1000L, p.y, sp, p.u, man ? "MAN" : "AUT"));
        }
        return out;
    }

    /** A cascade's two sample lists, interleaved slave-then-master per second. */
    static final class Pair {
        final List<CplmNormalizedSample> master = new ArrayList<>(), slave = new ArrayList<>();

        List<CplmNormalizedSample> interleaved() {
            List<CplmNormalizedSample> out = new ArrayList<>();
            for (int i = 0; i < slave.size(); i++) {
                out.add(slave.get(i));
                out.add(master.get(i));
            }
            return out;
        }
    }

    /**
     * Master TIC (slow: K 0.5, tau 120 s, theta 10 s) on slave FIC (fast: K 1, tau 6 s, theta 1 s). Master SP 40 / 44 every
     * {@code masterStepS} from 10 min; the master output is the slave SP while the slave is in CAS; in AUT the slave holds its
     * own SP (the last master output) and the master drops to IMAN with its output tracking the slave SP (CENTUM).
     */
    static Pair cascade(String master, String slave, int seconds, int masterStepS, DoubleFunction<String> slaveMode,
                        DoubleFunction<String> masterMode) {
        Pi s = new Pi(1.0, 6, 1, 0.5, 6, 40);
        Pi m = new Pi(0.5, 120, 10, 2.0, 120, 20);
        m.u = 40;                                                      // master OP = slave SP target
        m.integral = 40;
        s.y = 40;
        s.u = 40;
        s.integral = 40;
        double slaveLocalSp = 40;
        Pair out = new Pair();
        DoubleUnaryOperator masterSp = t -> t < 600 ? 20 : ((int) ((t - 600) / masterStepS)) % 2 == 0 ? 22 : 20;
        for (int t = 0; t < seconds; t++) {
            String sm = slaveMode.apply(t), mm = masterMode.apply(t);
            boolean closed = sm.startsWith("CAS");
            boolean masterAuto = closed && ("AUT".equals(mm) || "CAS".equals(mm));
            double msp = masterSp.applyAsDouble(t);
            if (masterAuto) {
                double e = msp - m.y;
                m.integral = Math.max(0, Math.min(100, m.integral + m.kc * e / m.tiS));
                m.u = Math.max(0, Math.min(100, m.kc * e + m.integral));
            } else {
                if (!closed) m.u = slaveLocalSp;                       // IMAN: the output tracks the slave SP
                m.integral = m.u;
            }
            double sSp = closed ? m.u : slaveLocalSp;
            if (closed) slaveLocalSp = sSp;
            boolean slaveAuto = closed || "AUT".equals(sm);
            s.step(sSp, slaveAuto, Double.NaN);
            // master process: driven by the slave PV through its own lag and delay
            m.delay[m.head] = s.y;
            m.head = (m.head + 1) % m.delay.length;
            m.y += (m.k * m.delay[m.head] - m.y) / m.tauS;
            long ts = T0_MS + t * 1000L;
            out.slave.add(sample(slave, "FIC", ts, s.y, sSp, s.u, sm));
            out.master.add(sample(master, "TIC", ts + 100, m.y, msp, m.u, mm));
        }
        return out;
    }
}
