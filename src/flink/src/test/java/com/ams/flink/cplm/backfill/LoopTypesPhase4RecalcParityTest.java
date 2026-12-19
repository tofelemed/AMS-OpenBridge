package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.LivePathRig;
import com.ams.flink.cplm.config.BackfillBundles;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * CHG-344 / CHG-345 (loop types Phase 4, item 4.3), the parity proof: a cascade pair (master TIC-501 in AUT, slave FIC-502
 * in CAS but for one hour in AUT) whose structure the registry confirms 18 h into the data. The LIVE path (every live
 * operator, the confirmation reaching every control stream at its instant) and the bounded recalculation (the same rows
 * from the historian, the structure periods cplm-api sends as --structures-b64) give the same gate result for every
 * window - state, gates, cause and the pair record ({@code cascade}, its state segments included) - but for the lineage.
 * A recalculation that took today's structure for the whole range (the time-valid rule broken) differs.
 */
public class LoopTypesPhase4RecalcParityTest {
    static final String MASTER = "TIC-501", SLAVE = "FIC-502";
    static final long READ_FROM = GoldenDay.READ_FROM, HOUR = GoldenDay.HOUR, MARK = GoldenDay.MARK;
    static final long FIRST_MARK = GoldenDay.FIRST_MARK, LAST_MARK = FIRST_MARK + 2 * MARK;
    static final long CONFIRMED = READ_FROM + 18 * HOUR;
    static final String SID = "5d1b7c3e-6a2f-4e0b-9c41-7e2a1f0d8b63";
    private static final Set<String> LINEAGE = new HashSet<>(Arrays.asList("purpose", "analysis_run_id", "calculation_source",
            "relationship_revision"));

    static String structure(String loop, boolean withValidFrom) {
        boolean master = MASTER.equals(loop);
        String vf = withValidFrom ? ",\"validFrom\":\"" + Instant.ofEpochMilli(CONFIRMED) + "\"" : "";
        return "{\"version\":1,\"normalMode\":\"" + (master ? "AUT" : "CAS") + "\",\"memberships\":[{\"structureId\":\"" + SID
                + "\",\"kind\":\"CASCADE\",\"role\":\"" + (master ? "MASTER" : "SLAVE") + "\",\"outputDrives\":\""
                + (master ? "SLAVE_SP" : "VALVE") + "\"" + vf + ",\"partners\":[{\"loopId\":\"" + (master ? SLAVE : MASTER)
                + "\",\"role\":\"" + (master ? "SLAVE" : "MASTER") + "\"}]}]}";
    }

    /** The registry's envelope: evidence and engineering scales, and the structure once confirmed. */
    static String envelope(String loop, String structure) {
        StringBuilder p = new StringBuilder("[{\"name\":\"cplm.loop.evidence\",\"value\":").append(quote("{\"peers\":[]}")).append('}');
        p.append(",{\"name\":\"cplm.loop.engineering\",\"value\":")
                .append(quote("{\"pvEngMin\":0,\"pvEngMax\":200,\"opEngMin\":0,\"opEngMax\":100}")).append('}');
        if (structure != null) p.append(",{\"name\":\"cplm.loop.structure\",\"value\":").append(quote(structure)).append('}');
        return "{\"calcInstanceId\":\"" + loop + "\",\"parameters\":" + p.append(']') + "}";
    }

    static String quote(String s) {
        return "\"" + s.replace("\\", "\\\\").replace("\"", "\\\"") + "\"";
    }

    static double masterOp(long k, long t) {
        return 50 + 8 * Math.sin(2 * Math.PI * t / (40.0 * GoldenDay.MIN) + 1) + 0.5 * GoldenDay.noise(k, 12);
    }

    static boolean slaveClosed(long t) {
        return !(t >= 21 * HOUR && t < 22 * HOUR);
    }

    static FakeHistorian.Point point(String loop, long k) {
        long ts = GoldenDay.ts(k);
        long t = ts - READ_FROM;
        if (MASTER.equals(loop)) {
            double pv = 80 + Math.sin(2 * Math.PI * t / (40.0 * GoldenDay.MIN)) + 0.1 * GoldenDay.noise(k, 11);
            return new FakeHistorian.Point(ts, pv, 80, masterOp(k, t), null, "AUT", "GOOD");
        }
        boolean closed = slaveClosed(t);
        double sp = closed ? masterOp(k, t) : 50;
        double pv = sp + 0.4 * GoldenDay.noise(k, 13);
        double op = 40 + 0.5 * (sp - 50) + GoldenDay.noise(k, 14);
        return new FakeHistorian.Point(ts, pv, sp, op, null, closed ? "CAS" : "AUT", "GOOD");
    }

    static long lastK() {
        return (LAST_MARK - READ_FROM) / GoldenDay.GRID_MS - 1;
    }

    static FakeHistorian.Series series(String loop) {
        return (fromMs, toMs) -> {
            List<FakeHistorian.Point> out = new ArrayList<>();
            for (long k = Math.max(0, (fromMs - READ_FROM) / GoldenDay.GRID_MS - 1); k <= lastK(); k++) {
                long ts = GoldenDay.ts(k);
                if (ts >= toMs) break;
                if (ts >= fromMs) out.add(point(loop, k));
            }
            return out;
        };
    }

    /** --structures-b64 as cplm-api writes it: each member's period from {@code fromMs}, open-ended. */
    static String structuresB64(long fromMs, boolean withValidFrom) {
        ArrayNode a = GoldenDay.M.createArrayNode();
        for (String loop : Arrays.asList(MASTER, SLAVE)) {
            ObjectNode n = a.addObject();
            n.put("loop_id", loop);
            n.put("from_ms", fromMs);
            n.putNull("to_ms");
            n.put("structure", structure(loop, withValidFrom));
        }
        return GoldenDay.b64(a.toString());
    }

    static List<String> registryNow() {
        return Arrays.asList(envelope(MASTER, structure(MASTER, true)), envelope(SLAVE, structure(SLAVE, true)));
    }

    /** The live path: the registry without structures, the confirmation at its instant, every tuple in time order. */
    static List<String> live() throws Exception {
        List<String> control = Arrays.asList(envelope(MASTER, null), envelope(SLAVE, null));
        boolean confirmed = false;
        try (LivePathRig rig = new LivePathRig(GoldenDay.SITE, BackfillBundles.KEY, control)) {
            for (long k = 0; k <= lastK(); k++) {
                if (!confirmed && GoldenDay.ts(k) >= CONFIRMED) {
                    for (String r : registryNow()) rig.control(r);
                    confirmed = true;
                }
                for (String loop : Arrays.asList(MASTER, SLAVE)) rig.tuple(GoldenDay.tuple(loop, point(loop, k)));
            }
            rig.clock(LAST_MARK);
            return rig.verdicts();
        }
    }

    static List<String> recalc(String structuresB64) throws Exception {
        RecalcPlan p = CplmBackfillRecalcJobTest.plan(Arrays.asList(MASTER, SLAVE), GoldenDay.RECALC_READ_FROM, FIRST_MARK, LAST_MARK, null,
                "--structures-b64", structuresB64);   // CHG-421: the planner's read-from (disjoint persistence warm-up)
        RecalcLoopFn fn = new RecalcLoopFn(p, registryNow(), new FakeHistorian(true));
        fn.open(new org.apache.flink.configuration.Configuration());
        List<String> out = new ArrayList<>();
        for (String loop : p.loopIds()) fn.recalculate(loop, out::add, record -> { });
        return out;
    }

    static Map<String, ObjectNode> byWindow(List<String> json, boolean live) throws Exception {
        Map<String, ObjectNode> out = new TreeMap<>();
        for (String j : json) {
            ObjectNode n = (ObjectNode) GoldenDay.M.readTree(j);
            long end = n.path("windowEndMs").asLong();
            if (live && (end < FIRST_MARK || end > LAST_MARK)) continue;
            String key = n.path("loop_id").asText() + "|" + n.path("window_kind").asText() + "|" + end;
            if (out.put(key, n) != null) fail("two rows for " + key);
        }
        return out;
    }

    static ObjectNode strip(ObjectNode n) {
        ObjectNode c = n.deepCopy();
        removeLineage(c);
        return c;
    }

    static void removeLineage(JsonNode n) {
        if (n.isObject()) ((ObjectNode) n).remove(LINEAGE);
        if (n.isContainerNode()) for (JsonNode child : n) removeLineage(child);
    }

    static String diff(ObjectNode a, ObjectNode b) {
        StringBuilder sb = new StringBuilder();
        Set<String> names = new java.util.TreeSet<>();
        a.fieldNames().forEachRemaining(names::add);
        b.fieldNames().forEachRemaining(names::add);
        for (String f : names) {
            if (!a.path(f).equals(b.path(f))) sb.append(f).append(": live=").append(a.path(f)).append(" recalc=").append(b.path(f)).append("; ");
        }
        return sb.toString();
    }

    @Test
    public void aRecalculatedCascadeWindowEqualsTheLiveOne() throws Exception {
        FakeHistorian.DEVICES.put(GoldenDay.device(MASTER), series(MASTER));
        FakeHistorian.DEVICES.put(GoldenDay.device(SLAVE), series(SLAVE));
        Map<String, ObjectNode> liveRows = byWindow(live(), true);
        Map<String, ObjectNode> recalcRows = byWindow(recalc(structuresB64(CONFIRMED, true)), false);

        int marks = (int) ((LAST_MARK - FIRST_MARK) / MARK) + 1;
        assertEquals("2 loops x 2 kinds x " + marks + " marks", 2 * 2 * marks, liveRows.size());
        assertEquals("the same windows", liveRows.keySet(), recalcRows.keySet());
        for (String key : liveRows.keySet()) {
            ObjectNode l = strip(liveRows.get(key)), r = strip(recalcRows.get(key));
            if (!l.equals(r)) fail(key + " differs: " + diff(l, r));
        }

        // the windows really judged the pair: a cascade record on both members, the slave's AUT hour as open time,
        // state segments from before the confirmation (unknown pair time) to the end, the same cause on both
        boolean sawOpen = false;
        for (ObjectNode n : liveRows.values()) {
            JsonNode c = n.path("cascade");
            assertTrue(n.path("loop_id") + " carries the pair record", c.isObject());
            assertEquals(SID, c.path("structure_id").asText());
            assertEquals(MASTER.equals(n.path("loop_id").asText()) ? "MASTER" : "SLAVE", c.path("role").asText());
            assertTrue("state segments", c.path("state_segments").isArray() && c.path("state_segments").size() > 0);
            if (c.path("state_shares").path("OPEN").asDouble() + c.path("state_shares").path("OPEN_SLAVE_MANUAL").asDouble() > 0) sawOpen = true;
        }
        assertTrue("the slave's AUT hour is open cascade time", sawOpen);

        // the time-valid rule matters: today's structure over the whole range gives other windows
        Map<String, ObjectNode> wrong = byWindow(recalc(structuresB64(READ_FROM - GoldenDay.DAY, false)), false);
        boolean differs = false;
        for (String key : liveRows.keySet()) differs |= !strip(liveRows.get(key)).equals(strip(wrong.get(key)));
        assertTrue("a recalculation that ignores the structure's start differs from live", differs);
    }

    /** A loop in no structure walks exactly as before Phase 4: no structure lookup, no partner read. */
    @Test
    public void aStandaloneLoopGetsNoPairInputs() throws Exception {
        FakeHistorian.DEVICES.put(GoldenDay.device(MASTER), series(MASTER));
        RecalcPlan p = CplmBackfillRecalcJobTest.plan(Collections.singletonList(MASTER), READ_FROM, FIRST_MARK, FIRST_MARK, null);
        List<String> registry = Collections.singletonList(envelope(MASTER, null));
        RecalcWalk.Inputs in = RecalcLoopFn.inputs(p, registry, new FakeHistorian(true), MASTER);
        assertNull("no structure timeline: the walk stamps as before", in.structureAt);
        assertTrue(in.partners == null || in.partners.isEmpty());
        assertTrue(RecalcWalk.partnerCopies(in).isEmpty());
        // and with --structures-b64 naming other loops only, it is still standalone
        RecalcPlan q = CplmBackfillRecalcJobTest.plan(Collections.singletonList(MASTER), READ_FROM, FIRST_MARK, FIRST_MARK, null,
                "--structures-b64", GoldenDay.b64("[{\"loop_id\":\"X-1\",\"from_ms\":0,\"to_ms\":null,\"structure\":null}]"));
        assertNull(RecalcLoopFn.inputs(q, registry, new FakeHistorian(true), MASTER).structureAt);
        assertFalse(q.structures.lists(MASTER));
    }
}
