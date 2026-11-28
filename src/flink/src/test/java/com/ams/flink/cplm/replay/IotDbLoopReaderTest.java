package com.ams.flink.cplm.replay;

import com.ams.flink.cplm.CplmNormalizedSample;
import org.apache.iotdb.tsfile.file.metadata.enums.TSDataType;
import org.apache.iotdb.tsfile.read.common.Field;
import org.apache.iotdb.tsfile.read.common.RowRecord;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Iterator;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/**
 * CHG-102 5c: the historian read loop shared by the bounded replay source and the on-demand evaluation job - 6 h
 * pages over the requested range, the IoTDB column order, incomplete rows skipped, the quality assumption stamped,
 * and the row cap the on-demand job enforces.
 */
public class IotDbLoopReaderTest {
    private static final long H = 3_600_000L;
    private static final String DEV = "root.hdpe.cpm.FIC_101";

    private static Field dbl(double v) {
        Field f = new Field(TSDataType.DOUBLE);
        f.setDoubleV(v);
        return f;
    }

    private static Field flt(float v) {
        Field f = new Field(TSDataType.FLOAT);
        f.setFloatV(v);
        return f;
    }

    private static Field text(String v) {
        Field f = new Field(TSDataType.TEXT);
        f.setBinaryV(new org.apache.iotdb.tsfile.utils.Binary(v.getBytes(java.nio.charset.StandardCharsets.UTF_8)));
        return f;
    }

    private static RowRecord row(long ts, Field pv, Field sp, Field op, Field vp, Field mode) {
        RowRecord r = new RowRecord(ts);
        for (Field f : new Field[]{pv, sp, op, vp, mode}) r.addField(f);
        return r;
    }

    /** CHG-232: a row of a device that has the quality measurement (the sixth column). */
    private static RowRecord row(long ts, Field pv, Field sp, Field op, Field vp, Field mode, Field quality) {
        RowRecord r = row(ts, pv, sp, op, vp, mode);
        r.addField(quality);
        return r;
    }

    /** A fake querier: records the SQL, answers each page with the rows inside it. */
    private static final class Fake implements IotDbLoopReader.Querier {
        final List<String> sql = new ArrayList<>();
        final List<RowRecord> rows;
        final boolean withQuality;

        Fake(RowRecord... rows) {
            this(false, rows);
        }

        Fake(boolean withQuality, RowRecord... rows) {
            this.withQuality = withQuality;
            this.rows = Arrays.asList(rows);
        }

        @Override
        public IotDbLoopReader.Rows query(String q) {
            sql.add(q);
            long from = Long.parseLong(q.replaceAll(".*time >= (\\d+).*", "$1"));
            long to = Long.parseLong(q.replaceAll(".*time < (\\d+).*", "$1"));
            List<RowRecord> page = new ArrayList<>();
            for (RowRecord r : rows) if (r.getTimestamp() >= from && r.getTimestamp() < to) page.add(r);
            Iterator<RowRecord> it = page.iterator();
            return new IotDbLoopReader.Rows() {
                @Override public List<String> columns() {
                    List<String> c = new ArrayList<>(Arrays.asList("Time", DEV + ".pv", DEV + ".sp", DEV + ".op", DEV + ".vp", DEV + ".mode"));
                    if (withQuality) c.add(DEV + ".quality");      // a device without the measurement returns no such column
                    return c;
                }
                @Override public boolean hasNext() { return it.hasNext(); }
                @Override public RowRecord next() { return it.next(); }
                @Override public void close() {}
            };
        }
    }

    @Test
    public void readsSixHourPagesInOrderAndStampsTheAssumption() throws Exception {
        long t0 = 1_762_128_000_000L;
        Fake fake = new Fake(
                row(t0, dbl(50.5), dbl(50), dbl(40), null, text("CAS")),
                row(t0 + 7 * H, flt(51.25f), dbl(50), dbl(41), dbl(39), null),
                row(t0 + 8 * H, null, dbl(50), dbl(41), null, null),          // no pv: not a tuple
                row(t0 + 12 * H + 1, dbl(52), dbl(50), dbl(42), null, null));
        List<CplmNormalizedSample> out = new ArrayList<>();
        long n = new IotDbLoopReader(DEV, "FIC-101", "FLOW", t0, t0 + 13 * H).read(fake, out::add, () -> true, Long.MAX_VALUE);
        assertEquals(3, n);
        assertEquals("13 h = three 6 h pages", 3, fake.sql.size());
        assertEquals("SELECT pv, sp, op, vp, mode, quality FROM " + DEV + " WHERE time >= " + t0 + " AND time < " + (t0 + 6 * H) + " ORDER BY time ASC",
                fake.sql.get(0));
        assertTrue(fake.sql.get(2).endsWith("time < " + (t0 + 13 * H) + " ORDER BY time ASC"));
        CplmNormalizedSample a = out.get(0), b = out.get(1);
        assertEquals("FIC-101", a.loopId);
        assertEquals("FLOW", a.loopType);
        assertEquals(50.5, a.pv, 0);
        assertEquals("CAS", a.mode);
        assertNull(a.vp);
        assertEquals("GOOD", a.quality);
        assertEquals(IotDbBoundedSource.QUALITY_PROTOCOL, a.roles.get("pv").qualityNative);
        assertTrue("no vp role without a vp value", !a.roles.containsKey("vp"));
        assertEquals(51.25, b.pv, 0);
        assertEquals("a missing mode reads AUT", "AUT", b.mode);
        assertEquals(39.0, b.vp, 0);
        assertEquals(t0 + 12 * H + 1, out.get(2).eventTsMs);
    }

    /**
     * CHG-232: a device with the quality measurement - each row carries the stored verdict exactly as the live parser
     * reads a tuple's {@code quality}: BAD / UNCERTAIN / UNKNOWN are not GOOD (G0 counts them), and the tuple stays valid
     * (the live parser never invalidates a tuple for its quality). A row written before the measurement existed (null)
     * keeps the old assumption, GOOD, labelled HISTORIAN_ASSUMED on its roles.
     */
    @Test
    public void readsQualityWhenTheColumnExists() throws Exception {
        long t0 = 1_762_128_000_000L;
        Fake fake = new Fake(true,
                row(t0, dbl(50), dbl(50), dbl(40), dbl(39), text("AUT"), text("BAD")),
                row(t0 + 5_000, dbl(50), dbl(50), dbl(40), null, text("AUT"), text("UNCERTAIN")),
                row(t0 + 10_000, dbl(50), dbl(50), dbl(40), null, text("AUT"), text("GOOD")),
                row(t0 + 15_000, dbl(50), dbl(50), dbl(40), null, text("AUT"), null),
                row(t0 + 20_000, dbl(50), dbl(50), dbl(40), null, text("AUT"), text("UNKNOWN")));
        List<CplmNormalizedSample> out = new ArrayList<>();
        new IotDbLoopReader(DEV, "FIC-101", "FLOW", t0, t0 + H).read(fake, out::add, () -> true, Long.MAX_VALUE);
        assertEquals(5, out.size());
        String[] expected = {"BAD", "UNCERTAIN", "GOOD", "GOOD", "UNKNOWN"};
        for (int i = 0; i < out.size(); i++) {
            CplmNormalizedSample s = out.get(i);
            assertEquals("row " + i, expected[i], s.normalizedQuality());
            assertEquals("row " + i + " good only when GOOD", "GOOD".equals(expected[i]), s.isGoodQuality());
            CplmNormalizedSample live = CplmNormalizedSample.fromJson("{\"loop_id\":\"FIC-101\",\"event_ts_ms\":" + s.eventTsMs
                    + ",\"pv\":50,\"sp\":50,\"op\":40,\"mode\":\"AUT\",\"quality\":\"" + expected[i] + "\"}");
            assertEquals("row " + i + ": valid exactly as the live parser says", live.isValid, s.isValid);
            assertEquals("row " + i + ": every role carries the tuple's verdict", expected[i], s.roles.get("pv").quality);
        }
        assertEquals("BAD", out.get(0).roles.get("vp").quality);
        assertTrue("a BAD VP is not evidence", !out.get(0).vpEligible(null));
        assertEquals("the stored word is the native quality", "UNCERTAIN", out.get(1).roles.get("op").qualityNative);
        assertEquals("a row older than the measurement keeps the labelled assumption",
                IotDbBoundedSource.QUALITY_PROTOCOL, out.get(3).roles.get("pv").qualityNative);
        assertEquals(IotDbBoundedSource.QUALITY_PROTOCOL, out.get(3).roles.get("mode").qualityNative);
    }

    @Test
    public void noQualityColumnReadsGoodAsBefore() throws Exception {
        long t0 = 1_762_128_000_000L;
        Fake fake = new Fake(row(t0, dbl(50), dbl(50), dbl(40), null, text("AUT")));
        List<CplmNormalizedSample> out = new ArrayList<>();
        new IotDbLoopReader(DEV, "FIC-101", "FLOW", t0, t0 + H).read(fake, out::add, () -> true, Long.MAX_VALUE);
        assertEquals("GOOD", out.get(0).quality);
        assertTrue(out.get(0).isValid);
        assertEquals("GOOD", out.get(0).roles.get("pv").quality);
        assertEquals(IotDbBoundedSource.QUALITY_PROTOCOL, out.get(0).roles.get("pv").qualityNative);
    }

    @Test
    public void moreRowsThanAllowedFailsTheRead() throws Exception {
        long t0 = 1_762_128_000_000L;
        Fake fake = new Fake(row(t0, dbl(1), dbl(1), dbl(1), null, null), row(t0 + 1, dbl(1), dbl(1), dbl(1), null, null),
                row(t0 + 2, dbl(1), dbl(1), dbl(1), null, null));
        try {
            new IotDbLoopReader(DEV, "FIC-101", null, t0, t0 + H).read(fake, s -> {}, () -> true, 2);
            fail("expected TooManyRowsException");
        } catch (IotDbLoopReader.TooManyRowsException e) {
            assertEquals(2, e.limit);
            assertTrue(e.getMessage().contains(DEV));
        }
    }

    @Test
    public void aCancelStopsBeforeTheNextPage() throws Exception {
        long t0 = 1_762_128_000_000L;
        Fake fake = new Fake(row(t0, dbl(1), dbl(1), dbl(1), null, null));
        long n = new IotDbLoopReader(DEV, "FIC-101", null, t0, t0 + 24 * H).read(fake, s -> {}, () -> false, Long.MAX_VALUE);
        assertEquals(0, n);
        assertTrue(fake.sql.isEmpty());
    }
}
