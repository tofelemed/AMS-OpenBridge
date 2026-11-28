package com.ams.flink.cplm;

import org.apache.flink.api.common.eventtime.Watermark;
import org.apache.flink.api.common.eventtime.WatermarkGenerator;
import org.apache.flink.api.common.eventtime.WatermarkOutput;
import org.apache.flink.api.common.eventtime.WatermarkStrategy;
import org.junit.Test;

import static org.junit.Assert.assertEquals;

/** CHG-231: the backfill source must never hold (or advance) the Long job's clock. */
public class AlwaysIdleWatermarksTest {

    private static final class FakeOutput implements WatermarkOutput {
        int idle, active, watermarks;
        @Override public void emitWatermark(Watermark w) { watermarks++; }
        @Override public void markIdle() { idle++; }
        @Override public void markActive() { active++; }
    }

    @Test
    public void periodicEmit_marks_idle_and_never_emits_watermark() {
        WatermarkGenerator<String> g = new AlwaysIdleWatermarks<String>();
        FakeOutput out = new FakeOutput();
        g.onEvent("{\"event_ts_ms\":5}", 5L, out);
        g.onPeriodicEmit(out);
        g.onPeriodicEmit(out);
        assertEquals(2, out.idle);
        assertEquals(0, out.watermarks);
        assertEquals(0, out.active);
    }

    @Test
    public void strategy_assigns_event_time_from_the_record() {
        WatermarkStrategy<String> s = AlwaysIdleWatermarks.strategy();
        long ts = s.createTimestampAssigner(null).extractTimestamp("{\"loop_id\":\"a\",\"event_ts_ms\":1234}", 7L);
        assertEquals(1234L, ts);
    }

    @Test
    public void strategy_generator_is_the_always_idle_one() {
        FakeOutput out = new FakeOutput();
        AlwaysIdleWatermarks.strategy().createWatermarkGenerator(null).onPeriodicEmit(out);
        assertEquals(1, out.idle);
        assertEquals(0, out.watermarks);
    }
}
