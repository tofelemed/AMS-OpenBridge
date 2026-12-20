package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.config.BackfillBundles;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.backfill.GoldenDay.DAY;
import static com.ams.flink.cplm.backfill.GoldenDay.HOUR;
import static com.ams.flink.cplm.backfill.GoldenDay.MIN;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;

/**
 * CHG-235 test support: the System Response day. Two FLOW loops under a PI controller (a first-order process with dead
 * time, simulated on the golden day's whole-second grid around 10 s), from the read start to the last mark:
 * <ul>
 *   <li>FIC-404: setpoint steps 50 / 54 every 150 min from 00:40 - just before the recalculated range starts (00:45);
 *       a 2 h hole 10:45-12:45 cutting the 10:40 step open (SOURCE_GAP); MANUAL 18:13-19:00 cutting the 18:10 step
 *       (MODE_TRANSFER); a last step at 29:42, still open at the last mark; its own LOOP bundle with a G12 value
 *       (G12.settling_relative_band 0.03), so the bundle names its events and changes its settling;</li>
 *   <li>FIC-606 (with VP): setpoint steps 30 / 33 every 150 min from 01:30; BAD quality 06:33-06:50 cutting the 06:30
 *       step - the VP stops being evidence, the applied input changes source (SOURCE_GAP).</li>
 * </ul>
 * The hole can be left out of the historian ({@link #registerHistorian(boolean)}): the gap a backfill fills.
 */
final class ResponseDay {
    static final String FIC4 = "FIC-404", FIC6 = "FIC-606";
    static final List<String> LOOPS = Arrays.asList(FIC4, FIC6);
    static final ObjectNode FIC4_BUNDLE = BackfillBundles.loopBundle(GoldenDay.SITE, FIC4, GoldenDay.FIC_PROFILE,
            "G12.settling_relative_band", 0.03);
    static final long FIC4_FIRST_STEP = READ_FROM + 40 * MIN;
    static final long HOLE_FROM = READ_FROM + 10 * HOUR + 45 * MIN, HOLE_TO = READ_FROM + 12 * HOUR + 45 * MIN;
    static final long FIC4_HOLE_STEP = READ_FROM + 10 * HOUR + 40 * MIN;
    static final long FIC4_LAST_STEP = READ_FROM + 29 * HOUR + 42 * MIN;
    private static final Sim FIC4_SIM = simulate(FIC4, 1.0, 90, 20, 1.0, 90, 10, 50, 4);
    private static final Sim FIC6_SIM = simulate(FIC6, 0.8, 40, 10, 0.8, 40, 6, 30, 3);

    private ResponseDay() {
    }

    /** One loop's simulated values per sample index k. */
    private static final class Sim {
        final double[] pv, sp, op;
        final boolean[] manual;

        Sim(int n) {
            pv = new double[n];
            sp = new double[n];
            op = new double[n];
            manual = new boolean[n];
        }
    }

    private static boolean in(long t, long from, long to) {
        return t >= from && t < to;
    }

    /** The setpoint at time ts: a step every 150 min from the loop's first, alternating base / base + step. */
    private static double setpoint(String loop, long ts, double base, double step) {
        long first = FIC4.equals(loop) ? FIC4_FIRST_STEP : READ_FROM + 90 * MIN;
        if (ts < first) return base;
        long n = (ts - first) / (150 * MIN) + 1;
        if (FIC4.equals(loop) && ts >= FIC4_LAST_STEP) n++;
        return n % 2 == 1 ? base + step : base;
    }

    private static boolean manual(String loop, long ts) {
        return FIC4.equals(loop) && in(ts, READ_FROM + 18 * HOUR + 13 * MIN, READ_FROM + 19 * HOUR);
    }

    /** A PI loop on a first-order process with dead time: PV = pv0 + K x OP(t - theta) at steady state; Euler per sample. */
    private static Sim simulate(String loop, double k, double tauS, double thetaS, double kc, double tiS, double pv0, double base, double step) {
        int n = (int) GoldenDay.lastK() + 1;
        Sim s = new Sim(n);
        double y = base, u = (base - pv0) / k, integral = u * tiS / kc;
        int delayed = 0;
        for (int i = 0; i < n; i++) {
            long ts = GoldenDay.ts(i);
            if (i > 0) {
                double dt = (ts - GoldenDay.ts(i - 1)) / 1000.0;
                while (delayed + 1 < i && GoldenDay.ts(delayed + 1) <= ts - thetaS * 1000) delayed++;
                y += dt / tauS * (k * s.op[delayed] + pv0 - y);
            }
            double pv = y + 0.02 * GoldenDay.noise(i, loop.hashCode());
            double sp = setpoint(loop, ts, base, step);
            boolean man = manual(loop, ts);
            if (!man) {
                double e = sp - pv;
                if (i > 0) integral += e * (ts - GoldenDay.ts(i - 1)) / 1000.0;
                u = Math.max(0, Math.min(100, kc * (e + integral / tiS)));
            }
            s.pv[i] = pv;
            s.sp[i] = sp;
            s.op[i] = u;
            s.manual[i] = man;
        }
        return s;
    }

    /** The k-th sample of {@code loop}; null inside the hole when {@code withHole}. */
    static FakeHistorian.Point point(String loop, long k, boolean withHole) {
        long ts = GoldenDay.ts(k);
        int i = (int) k;
        if (FIC4.equals(loop)) {
            if (withHole && in(ts, HOLE_FROM, HOLE_TO)) return null;
            return new FakeHistorian.Point(ts, FIC4_SIM.pv[i], FIC4_SIM.sp[i], FIC4_SIM.op[i], null, FIC4_SIM.manual[i] ? "MAN" : "AUT", "GOOD");
        }
        String q = in(ts, READ_FROM + 6 * HOUR + 33 * MIN, READ_FROM + 6 * HOUR + 50 * MIN) ? "BAD" : "GOOD";
        return new FakeHistorian.Point(ts, FIC6_SIM.pv[i], FIC6_SIM.sp[i], FIC6_SIM.op[i], FIC6_SIM.op[i] - 0.3, "AUT", q);
    }

    static FakeHistorian.Series series(String loop, boolean withHole) {
        return (fromMs, toMs) -> {
            List<FakeHistorian.Point> out = new ArrayList<>();
            for (long k = Math.max(0, (fromMs - READ_FROM) / GoldenDay.GRID_MS - 1); k <= GoldenDay.lastK(); k++) {
                long ts = GoldenDay.ts(k);
                if (ts >= toMs) break;
                FakeHistorian.Point p = ts >= fromMs ? point(loop, k, withHole) : null;
                if (p != null) out.add(p);
            }
            return out;
        };
    }

    static void registerHistorian(boolean withHole) {
        for (String loop : LOOPS) FakeHistorian.DEVICES.put(GoldenDay.device(loop), series(loop, withHole));
    }

    /** Both loops' live tuples in time order. */
    static List<String> tuplesInTimeOrder(boolean withHole) {
        List<String> out = new ArrayList<>();
        for (long k = 0; k <= GoldenDay.lastK(); k++) {
            for (String loop : LOOPS) {
                FakeHistorian.Point p = point(loop, k, withHole);
                if (p != null) out.add(GoldenDay.tuple(loop, p));
            }
        }
        return out;
    }

    /** What the live control streams read: FIC-404's bundle deployed a day before the data (no registry records). */
    static List<String> liveControl() {
        return BackfillBundles.deploy(FIC4_BUNDLE, "dep-fic-404", READ_FROM - DAY);
    }

    /** cplm-api's segment for one loop: FIC-404 under its bundle, FIC-606 under none. */
    static String[] args(String runId, String loop, long firstMark, long lastMark, String... extra) {
        return args(runId, loop, READ_FROM, firstMark, lastMark, extra);
    }

    static String[] args(String runId, String loop, long readFrom, long firstMark, long lastMark, String... extra) {
        String[] base = GoldenDay.args(runId, Collections.singletonList(loop), FIC4.equals(loop) ? FIC4_BUNDLE : null,
                readFrom, firstMark, lastMark, null);
        String[] out = Arrays.copyOf(base, base.length + extra.length);
        System.arraycopy(extra, 0, out, base.length, extra.length);
        return out;
    }

    // ── CHG-235 (ruling on concern 1): FIC-808, a capture open across the range start ──────────────────────────────────

    /**
     * FIC-808 (no bundle, no VP), for a run reading from 04:00 (range start 04:45): setpoint 50, then 52 at 00:30 (an
     * event closed long before the range), 56 at 01:45 - three hours before the range start, its PV oscillating (1.0 at
     * 300 s) until 06:15 so the capture never settles and closes at its 4 h limit, 05:45, inside the range - and 52 at
     * 07:00 (an event in the range). At 05:00, inside the open capture, the OP steps by 5: live sees no new event there; a
     * replay that missed the 01:45 step would take it for a fresh input step (under the default rule; with the CHG-443
     * strict rule --response-closed-loop-input-tests false an AUT output move is feedback, never a test input).
     */
    static final String FIC8 = "FIC-808";
    static final long FIC8_LONG_STEP = READ_FROM + HOUR + 45 * MIN;

    static FakeHistorian.Point point808(long k) {
        long ts = GoldenDay.ts(k);
        double t = (ts - READ_FROM) / 1000.0, h = 3600.0;
        double sp = t < 0.5 * h ? 50 : t < 1.75 * h ? 52 : t < 7 * h ? 56 : 52;
        double pv = t < 0.5 * h ? 50 : t < 1.75 * h ? 52 - 2 * Math.exp(-(t - 0.5 * h) / 60)
                : t < 6.25 * h ? 56 - 4 * Math.exp(-(t - 1.75 * h) / 60) + Math.sin(2 * Math.PI * (t - 1.75 * h) / 300)
                : t < 7 * h ? 56 : 52 + 4 * Math.exp(-(t - 7 * h) / 60);
        double op = 40 + (sp - 50) + (t >= 5 * h ? 5 : 0) + 0.05 * GoldenDay.noise(k, 808);
        return new FakeHistorian.Point(ts, pv + 0.02 * GoldenDay.noise(k, 8080), sp, op, null, "AUT", "GOOD");
    }

    static void register808() {
        FakeHistorian.DEVICES.put(GoldenDay.device(FIC8), (fromMs, toMs) -> {
            List<FakeHistorian.Point> out = new ArrayList<>();
            for (long k = Math.max(0, (fromMs - READ_FROM) / GoldenDay.GRID_MS - 1); k <= GoldenDay.lastK() && GoldenDay.ts(k) < toMs; k++) {
                if (GoldenDay.ts(k) >= fromMs) out.add(point808(k));
            }
            return out;
        });
    }

    static List<String> tuples808() {
        List<String> out = new ArrayList<>();
        for (long k = 0; k <= GoldenDay.lastK(); k++) out.add(GoldenDay.tuple(FIC8, point808(k)));
        return out;
    }
}
