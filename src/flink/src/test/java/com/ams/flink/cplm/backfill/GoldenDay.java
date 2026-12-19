package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.config.BackfillBundles;
import com.ams.flink.cplm.replay.IotDbBoundedSource;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.nio.charset.StandardCharsets;
import java.time.Instant;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Base64;
import java.util.List;

/**
 * CHG-232 test support: the synthetic golden day. Three loops on a 10 s grid whose timestamps sit on whole seconds
 * around it (intervals 11 s, 9 s, ... - the plant's pattern, so a per-window median says 11 s, never 10 s), 30 h 45 min
 * of data from the read start:
 * <ul>
 *   <li>FIC-101 (FLOW, with VP): a stiction-shaped 15-min cycle, a 2 h hole (14:00-16:00 on day 1), peers PIC-202 and
 *       TIC-909 (a peer with no data anywhere), and its own LOOP bundle lowering G0.coverage_min to 0.90 - so its 24 h
 *       windows across the hole (22/24 = 0.917) are evaluated, not INSUFFICIENT_DATA, only under the bundle; its
 *       registry asset id rides its samples and a profile override is keyed by that asset (the others have none);</li>
 *   <li>PIC-202 (PRESSURE): effort-shaped (a busy, noisy OP against a quiet PV at a steady setpoint, no cycle - a
 *       second family beside FIC-101's oscillation), MANUAL 22:00-24:00 (its 12 h windows read G1 WARN), peer
 *       FIC-101;</li>
 *   <li>LIC-303 (LEVEL): a PV freeze (G11 condition) at 02:00-03:30, OP at its high limit (G10 condition) at 04:00-05:00,
 *       BAD quality at 00:30-02:00 and a sprinkle of UNCERTAIN; registry step-test evidence.</li>
 * </ul>
 * The same values become the live tuples (the samples topic, schema 1.1 as ingestion writes it) and the historian rows.
 */
final class GoldenDay {
    static final ObjectMapper M = new ObjectMapper();
    static final String SITE = "hdpe";
    static final String PREFIX = "root.hdpe.cpm";
    static final long MIN = 60_000L, HOUR = 60 * MIN, DAY = 24 * HOUR, MARK = 15 * MIN;
    static final long GRID_MS = 10_000L;
    static final long READ_FROM = Instant.parse("2026-11-20T00:00:00Z").toEpochMilli();
    static final int PERSISTENCE = 3;
    static final long FIRST_MARK = READ_FROM + DAY + PERSISTENCE * MARK;
    static final long LAST_MARK = FIRST_MARK + 5 * HOUR;
    /** CHG-421: where cplm-api's plan reads from (BackfillRecalcPlanner.WarmupMs): the first mark's day plus (P - 1) days of
     *  warm-up, so the disjoint persistence windows live saw are in the recalculated history too (data starts at READ_FROM). */
    static final long RECALC_READ_FROM = FIRST_MARK - DAY - (PERSISTENCE - 1) * DAY;
    static final String FIC = "FIC-101", PIC = "PIC-202", LIC = "LIC-303", MISSING_PEER = "TIC-909";
    static final List<String> LOOPS = Arrays.asList(FIC, PIC, LIC);
    static final String FIC_PROFILE = "FLOW_FAST_SELF_REG";
    static final String FIC_ASSET = "8a6e1f40-2c1b-4d8e-9a57-3f1c0b6d2e91";
    static final ObjectNode FIC_BUNDLE = BackfillBundles.loopBundle(SITE, FIC, FIC_PROFILE, "G0.coverage_min", 0.90);

    private GoldenDay() {
    }

    /** CHG-235: by tag prefix, so the response and condition days' loops (FIC-404, LIC-707, ...) get theirs too. */
    static String loopType(String loop) {
        return loop.startsWith("FIC") ? "FLOW" : loop.startsWith("PIC") ? "PRESSURE" : "LEVEL";
    }

    static String device(String loop) {
        return IotDbBoundedSource.devicePathFor(PREFIX, loop);
    }

    /** Whole seconds around the 10 s grid: 0, 11, 20, 31, 40, ... (intervals 11 s and 9 s). */
    static long ts(long k) {
        return READ_FROM + k * GRID_MS + (k % 2 == 1 ? 1_000L : 0L);
    }

    /** The k of the last sample before the last mark. */
    static long lastK() {
        return (LAST_MARK - READ_FROM) / GRID_MS - 1;
    }

    /** A deterministic value in [-1, 1). */
    static double noise(long k, long salt) {
        long x = k * 0x9E3779B97F4A7C15L ^ salt * 0xC2B2AE3D27D4EB4FL;
        x ^= x >>> 31;
        x *= 0xBF58476D1CE4E5B9L;
        x ^= x >>> 29;
        return (x >>> 11) / (double) (1L << 53) * 2 - 1;
    }

    private static double tri(double x) {
        double f = x + 0.25 - Math.floor(x + 0.25);
        return 1 - 4 * Math.abs(f - 0.5);
    }

    private static boolean in(long t, double fromH, double toH) {
        return t >= fromH * HOUR && t < toH * HOUR;
    }

    /** The k-th sample of {@code loop}; null inside a hole. */
    static FakeHistorian.Point point(String loop, long k) {
        long ts = ts(k);
        long t = ts - READ_FROM;
        if (FIC.equals(loop)) {
            if (in(t, 14, 16)) return null;
            double phase = t / (double) (15 * MIN);
            double op = 45 + 6 * tri(phase);
            double pv = 50 + 2 * Math.tanh(4 * Math.sin(2 * Math.PI * (phase - 0.15))) + 0.05 * noise(k, 1);
            return new FakeHistorian.Point(ts, pv, 50, op, op - 0.3, "AUT", "GOOD");
        }
        if (PIC.equals(loop)) {
            double pv = 30 + 0.3 * noise(k, 2);
            double op = 55 + 4 * noise(k, 3);
            return new FakeHistorian.Point(ts, pv, 30, op, null, in(t, 22, 24) ? "MAN" : "AUT", "GOOD");
        }
        double pv = in(t, 26, 27.5) ? 61.234 : 60 + 1.5 * Math.sin(2 * Math.PI * t / (2.0 * HOUR)) + 0.2 * noise(k, 4);
        double op = in(t, 28, 29) ? 100.0 : 50 + 10 * Math.sin(2 * Math.PI * t / (2.0 * HOUR) + 1) + noise(k, 5);
        String q = in(t, 24.5, 26) ? "BAD" : k % 97 == 0 ? "UNCERTAIN" : "GOOD";
        return new FakeHistorian.Point(ts, pv, 60, op, null, "AUT", q);
    }

    /** The loop's rows in [fromMs, toMs). */
    static FakeHistorian.Series series(String loop) {
        return (fromMs, toMs) -> {
            List<FakeHistorian.Point> out = new ArrayList<>();
            long k0 = Math.max(0, (fromMs - READ_FROM) / GRID_MS - 1);
            for (long k = k0; k <= lastK(); k++) {
                long ts = ts(k);
                if (ts >= toMs) break;
                FakeHistorian.Point p = ts >= fromMs ? point(loop, k) : null;
                if (p != null) out.add(p);
            }
            return out;
        };
    }

    static void registerHistorian() {
        for (String loop : LOOPS) FakeHistorian.DEVICES.put(device(loop), series(loop));
    }

    /** The live tuple ingestion writes for a point (LoopJoiner.ToJson, schema 1.1, every role with the tuple's quality). */
    static String tuple(String loop, FakeHistorian.Point p) {
        ObjectNode n = M.createObjectNode();
        n.put("loop_id", loop);
        n.put("event_ts_ms", p.ts);
        n.put("ingest_ts_ms", p.ts + 700);
        n.put("pv", p.pv);
        n.put("sp", p.sp);
        n.put("op", p.op);
        if (p.vp != null) n.put("vp", p.vp);
        n.put("mode", p.mode);
        n.put("quality", p.quality);
        n.put("loop_type", loopType(loop));
        n.put("site", SITE);
        if (FIC.equals(loop)) n.put("asset_uuid", FIC_ASSET);              // ingestion writes it only when the loop has one
        n.put("schema_version", "1.1");
        n.put("binding_revision", 1);
        n.put("grid_seconds", GRID_MS / 1000);
        ObjectNode roles = n.putObject("roles");
        role(roles, "pv", p.pv, null, p);
        role(roles, "sp", p.sp, null, p);
        role(roles, "op", p.op, null, p);
        if (p.vp != null) role(roles, "vp", p.vp, null, p); else roles.putNull("vp");
        role(roles, "mode", null, p.mode, p);
        return n.toString();
    }

    private static void role(ObjectNode roles, String name, Double value, String text, FakeHistorian.Point p) {
        ObjectNode r = roles.putObject(name);
        if (value != null) r.put("value", value); else r.put("value", text);
        r.put("sample_ts_ms", p.ts);
        r.put("verified_ts_ms", p.ts);
        r.put("quality", p.quality);
        r.put("quality_native", p.quality);
        r.put("held", false);
        r.put("age_ms", 0);
    }

    /** Every loop's tuples in time order (one loop after another at the same instant). */
    static List<String> tuplesInTimeOrder() {
        List<String> out = new ArrayList<>();
        for (long k = 0; k <= lastK(); k++) {
            for (String loop : LOOPS) {
                FakeHistorian.Point p = point(loop, k);
                if (p != null) out.add(tuple(loop, p));
            }
        }
        return out;
    }

    /**
     * The registry's metadata-plane records: each loop's evidence (peers, step test) as a parameter-set envelope, and a
     * profile override keyed by FIC-101's ASSET id - resolved only by a job that knows the asset (fix round 1 (a)).
     */
    static List<String> registry() {
        return Arrays.asList(
                envelope(FIC, "cplm.loop.evidence", "{\"peers\":[\"" + PIC + "\",\"" + MISSING_PEER + "\"],\"hasPeerLinks\":true}"),
                envelope(PIC, "cplm.loop.evidence", "{\"peers\":[\"" + FIC + "\"],\"hasPeerLinks\":true}"),
                envelope(LIC, "cplm.loop.evidence", "{\"peers\":[],\"hasStepTest\":true}"),
                envelope(FIC_ASSET, "cplm.dynamics.override", "{\"class\":\"FIC\",\"opDeadbandPct\":0.5}"));
    }

    static String envelope(String key, String name, String value) {
        ObjectNode n = M.createObjectNode();
        n.put("calcInstanceId", key);
        ObjectNode p = n.putArray("parameters").addObject();
        p.put("name", name);
        p.put("value", value);
        return n.toString();
    }

    /** What every live control stream reads: the registry, then FIC-101's bundle deployed a day before the data. */
    static List<String> liveControl() {
        List<String> out = new ArrayList<>(registry());
        out.addAll(BackfillBundles.deploy(FIC_BUNDLE, "dep-fic-101", READ_FROM - DAY));
        return out;
    }

    static String b64(String json) {
        return Base64.getEncoder().encodeToString(json.getBytes(StandardCharsets.UTF_8));
    }

    /** --loops-b64 exactly as cplm-api writes it. */
    static String loopsB64(List<String> loops) {
        ArrayNode a = M.createArrayNode();
        for (String loop : loops) {
            ObjectNode l = a.addObject();
            l.put("loop_id", loop);
            l.put("site", SITE);
            l.put("loop_type", loopType(loop));
            l.put("iotdb_device", device(loop));
            if (FIC.equals(loop)) l.put("asset_uuid", FIC_ASSET); else l.putNull("asset_uuid");   // cplm-api: null when none
        }
        return b64(a.toString());
    }

    /** cplm-api's BackfillArgs for one segment, split on spaces as Flink's REST run splits programArgs. */
    static String[] args(String runId, List<String> loops, boolean withBundle, long readFrom, long firstMark, long lastMark, String targetsJson) {
        return args(runId, loops, withBundle ? FIC_BUNDLE : null, readFrom, firstMark, lastMark, targetsJson);
    }

    /** CHG-235: the same for any bundle (null = none governs the segment). */
    static String[] args(String runId, List<String> loops, ObjectNode bundle, long readFrom, long firstMark, long lastMark, String targetsJson) {
        StringBuilder sb = new StringBuilder();
        sb.append("--analysis-run-id ").append(runId).append(" --loops-b64 ").append(loopsB64(loops))
                .append(" --read-from-ms ").append(readFrom).append(" --first-mark-ms ").append(firstMark)
                .append(" --last-mark-ms ").append(lastMark);
        if (targetsJson != null) sb.append(" --targets-b64 ").append(b64(targetsJson));
        if (bundle != null) sb.append(" --bundle-hash ").append(BackfillBundles.hash(bundle))
                .append(" --bundle-properties-b64 ").append(b64(BackfillBundles.liveProperties(bundle)));
        sb.append(" --parallelism 2 --brokers kafka:9092");
        return sb.toString().split(" ");
    }
}
