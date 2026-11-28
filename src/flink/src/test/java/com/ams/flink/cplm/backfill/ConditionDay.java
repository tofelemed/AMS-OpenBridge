package com.ams.flink.cplm.backfill;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

import static com.ams.flink.cplm.backfill.GoldenDay.HOUR;
import static com.ams.flink.cplm.backfill.GoldenDay.MIN;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;

/**
 * CHG-235 test support: two LEVEL loops whose G10 / G11 conditions cover every rule of the recalculated condition events,
 * on the golden day's grid and range (recalculated events: ending in [00:45, 29:45]):
 * <ul>
 *   <li>LIC-707: no data before 02:00; a freeze from its first sample to 02:30 (truncated by the read start - never sent);
 *       a freeze 05:00-07:00, which the live side saw with a hole 06:00-06:30 ({@code liveHole}: closed SOURCE_GAP, then
 *       restarted) - the gap a backfill fills;</li>
 *   <li>LIC-708: a freeze 00:05-00:25 (ends before the range: never sent); a freeze 00:30-01:00 (starts in the warm-up,
 *       ends in the range: sent); OP at its low limit 03:00-04:00;
 *       a freeze 08:00-09:00 cut by a 10 min hole 08:30-08:40 that the historian has too (SOURCE_GAP, then a restart);
 *       a freeze from 29:30 still open at the last mark (never sent).</li>
 * </ul>
 */
final class ConditionDay {
    static final String LIC7 = "LIC-707", LIC8 = "LIC-708";
    static final List<String> LOOPS = Arrays.asList(LIC7, LIC8);
    static final long LIC7_FROM = READ_FROM + 2 * HOUR;

    private ConditionDay() {
    }

    private static boolean in(long t, double fromH, double toH) {
        return t >= fromH * HOUR && t < toH * HOUR;
    }

    /** The k-th sample; null where the loop has no data (LIC-707 before 02:00, LIC-708's hole, the live hole). */
    static FakeHistorian.Point point(String loop, long k, boolean liveHole) {
        long ts = GoldenDay.ts(k);
        long t = ts - READ_FROM;
        double moving = 60 + 1.5 * Math.sin(2 * Math.PI * t / (2.0 * HOUR)) + 0.2 * GoldenDay.noise(k, loop.hashCode());
        double op = 50 + 10 * Math.sin(2 * Math.PI * t / (2.0 * HOUR) + 1) + GoldenDay.noise(k, loop.hashCode() + 1);
        double pv;
        if (LIC7.equals(loop)) {
            if (ts < LIC7_FROM || (liveHole && in(t, 6, 6.5))) return null;
            pv = in(t, 2, 2.5) ? 61.234 : in(t, 5, 7) ? 58.5 : moving;
        } else {
            if (t >= 8.5 * HOUR && t < 8 * HOUR + 40 * MIN) return null;
            pv = in(t, 5 / 60.0, 25 / 60.0) ? 58.0 : in(t, 0.5, 1) ? 59.0 : in(t, 8, 9) ? 62.0 : t >= 29.5 * HOUR ? 63.0 : moving;
            if (in(t, 3, 4)) op = 0.0;
        }
        return new FakeHistorian.Point(ts, pv, 60, op, null, "AUT", "GOOD");
    }

    static FakeHistorian.Series series(String loop, boolean liveHole) {
        return (fromMs, toMs) -> {
            List<FakeHistorian.Point> out = new ArrayList<>();
            for (long k = Math.max(0, (fromMs - READ_FROM) / GoldenDay.GRID_MS - 1); k <= GoldenDay.lastK(); k++) {
                long ts = GoldenDay.ts(k);
                if (ts >= toMs) break;
                FakeHistorian.Point p = ts >= fromMs ? point(loop, k, liveHole) : null;
                if (p != null) out.add(p);
            }
            return out;
        };
    }

    /** The historian as a backfill left it: no live hole (LIC-708's own hole stays: the source never had it). */
    static void registerHistorian() {
        for (String loop : LOOPS) FakeHistorian.DEVICES.put(GoldenDay.device(loop), series(loop, false));
    }

    /** The loops' live tuples at sample index k (the live hole when {@code liveHole}). */
    static List<String> tuples(long k, boolean liveHole) {
        List<String> out = new ArrayList<>();
        for (String loop : LOOPS) {
            FakeHistorian.Point p = point(loop, k, liveHole);
            if (p != null) out.add(GoldenDay.tuple(loop, p));
        }
        return out;
    }
}
