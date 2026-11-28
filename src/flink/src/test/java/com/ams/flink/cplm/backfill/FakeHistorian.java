package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.ondemand.EvaluationSources;
import com.ams.flink.cplm.replay.IotDbLoopReader;
import org.apache.iotdb.tsfile.file.metadata.enums.TSDataType;
import org.apache.iotdb.tsfile.read.common.Field;
import org.apache.iotdb.tsfile.read.common.RowRecord;

import java.io.Serializable;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.Iterator;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

/**
 * CHG-232 test support: an IoTDB stand-in for the recalculation job. Each device's rows come from a {@link Series}
 * (registered statically - the job serialises its historian into the operators); a read goes through the real
 * {@link IotDbLoopReader} (6 h pages, column order, quality) over a fake query. An unknown device answers no rows and
 * no value columns, as IoTDB does for a path that holds nothing. Every read is recorded.
 */
final class FakeHistorian implements EvaluationSources.Historian {
    private static final long serialVersionUID = 1L;
    static final Map<String, Series> DEVICES = new ConcurrentHashMap<>();
    static final List<String> READS = Collections.synchronizedList(new ArrayList<>());

    /** One stored row: the values of a sample. {@code quality} null = a row written before the measurement existed. */
    static final class Point implements Serializable {
        private static final long serialVersionUID = 1L;
        final long ts;
        final double pv, sp, op;
        final Double vp;
        final String mode, quality;

        Point(long ts, double pv, double sp, double op, Double vp, String mode, String quality) {
            this.ts = ts;
            this.pv = pv;
            this.sp = sp;
            this.op = op;
            this.vp = vp;
            this.mode = mode;
            this.quality = quality;
        }
    }

    /** A device's rows in [fromMs, toMs), time-ordered. */
    interface Series extends Serializable {
        List<Point> between(long fromMs, long toMs);
    }

    private final boolean withQuality;

    /** {@code withQuality}: the devices carry the quality measurement (Task 1.6); false = an older historian. */
    FakeHistorian(boolean withQuality) {
        this.withQuality = withQuality;
    }

    static void reset() {
        DEVICES.clear();
        READS.clear();
    }

    @Override
    public List<CplmNormalizedSample> read(String device, String loopId, String loopType, long fromMs, long toMs, long maxRows) throws Exception {
        READS.add(device + "|" + loopId + "|" + fromMs + "|" + toMs + "|" + maxRows);
        Series series = DEVICES.get(device);
        List<CplmNormalizedSample> out = new ArrayList<>();
        new IotDbLoopReader(device, loopId, loopType, fromMs, toMs).read(sql -> page(device, series, sql), out::add, () -> true, maxRows);
        return out;
    }

    /** The same read, counted instead of held (a row-limit test on a dense loop needs no samples in memory). */
    long count(String device, String loopId, long fromMs, long toMs, long maxRows) throws Exception {
        Series series = DEVICES.get(device);
        return new IotDbLoopReader(device, loopId, null, fromMs, toMs).read(sql -> page(device, series, sql), s -> { }, () -> true, maxRows);
    }

    private IotDbLoopReader.Rows page(String device, Series series, String sql) {
        long from = Long.parseLong(sql.replaceAll(".*time >= (\\d+).*", "$1"));
        long to = Long.parseLong(sql.replaceAll(".*time < (\\d+).*", "$1"));
        List<RowRecord> rows = new ArrayList<>();
        if (series != null) for (Point p : series.between(from, to)) rows.add(row(p));
        Iterator<RowRecord> it = rows.iterator();
        List<String> columns = new ArrayList<>(Collections.singletonList("Time"));
        if (series != null) {
            columns.addAll(Arrays.asList(device + ".pv", device + ".sp", device + ".op", device + ".vp", device + ".mode"));
            if (withQuality) columns.add(device + ".quality");
        }
        return new IotDbLoopReader.Rows() {
            @Override public List<String> columns() { return columns; }
            @Override public boolean hasNext() { return it.hasNext(); }
            @Override public RowRecord next() { return it.next(); }
            @Override public void close() {}
        };
    }

    private RowRecord row(Point p) {
        RowRecord r = new RowRecord(p.ts);
        r.addField(dbl(p.pv));
        r.addField(dbl(p.sp));
        r.addField(dbl(p.op));
        r.addField(p.vp == null ? null : dbl(p.vp));
        r.addField(text(p.mode));
        if (withQuality) r.addField(p.quality == null ? null : text(p.quality));
        return r;
    }

    private static Field dbl(double v) {
        Field f = new Field(TSDataType.DOUBLE);
        f.setDoubleV(v);
        return f;
    }

    private static Field text(String v) {
        Field f = new Field(TSDataType.TEXT);
        f.setBinaryV(new org.apache.iotdb.tsfile.utils.Binary(v.getBytes(StandardCharsets.UTF_8)));
        return f;
    }
}
