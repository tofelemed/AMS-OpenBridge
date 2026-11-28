package com.ams.flink.cplm;

import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.streaming.api.functions.source.SourceFunction;
import org.apache.flink.streaming.api.watermark.Watermark;
import org.apache.flink.util.CloseableIterator;
import org.apache.flink.util.Collector;
import com.ams.flink.cplm.evidence.EvidencePolicy;
import org.junit.Before;
import org.junit.Test;

import java.util.concurrent.atomic.AtomicLong;

import static org.junit.Assert.assertEquals;

/**
 * CHG-231: a sample that is late for every window is dropped, and {@code lateSamplesDropped} counts it. Behaviour is
 * unchanged: the drop still emits nothing and buffers nothing; only the counter is new.
 */
public class ShortLateCounterTest {

    private static final long T0 = 1_735_689_600_000L;
    static final AtomicLong LATE = new AtomicLong();
    static final AtomicLong BUFFERED = new AtomicLong();

    /** The operator under test; reads the counter and the buffer size after every sample. */
    static final class Probe extends ShortFeatureBufferFn {
        Probe() {
            super(new EvidencePolicy(EvidencePolicy.Mode.NONE), 0);
        }

        @Override
        public void processElement(CplmNormalizedSample s, Context ctx, Collector<CplmShortFeatureResult> out) throws Exception {
            super.processElement(s, ctx, out);
            LATE.set(lateDroppedCount());
            BUFFERED.set(bufferedSizeSlow());
        }
    }

    /** One sample at T0, one 3 h later with the watermark moved up to it, then a sample at T0 again: late for all. */
    static final class Feed implements SourceFunction<CplmNormalizedSample> {
        private final boolean addLate;

        Feed(boolean addLate) {
            this.addLate = addLate;
        }

        private static CplmNormalizedSample sample(long ts) {
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.loopId = "L1";
            s.site = "hdpe";
            s.gridSeconds = 5;
            s.eventTsMs = ts;
            s.ingestTsMs = ts + 300;
            s.sp = 50;
            s.pv = 50;
            s.op = 40;
            s.mode = "AUTO";
            s.quality = "GOOD";
            s.resolvedProfile = CplmLoopDynamicsProfile.resolve("L1", null, null);
            return s;
        }

        @Override
        public void run(SourceContext<CplmNormalizedSample> ctx) {
            long later = T0 + 3 * 3_600_000L;
            ctx.collectWithTimestamp(sample(T0), T0);
            ctx.collectWithTimestamp(sample(later), later);
            ctx.emitWatermark(new Watermark(later));
            if (addLate) ctx.collectWithTimestamp(sample(T0), T0);
        }

        @Override
        public void cancel() {
        }
    }

    @Before
    public void reset() {
        LATE.set(-1);
        BUFFERED.set(-1);
    }

    private static void run(Feed feed) throws Exception {
        StreamExecutionEnvironment env = StreamExecutionEnvironment.createLocalEnvironment(1);
        env.setStateBackend(new HashMapStateBackend());
        try (CloseableIterator<CplmShortFeatureResult> it = env.addSource(feed).keyBy(x -> x.loopId)
                .process(new Probe()).executeAndCollect()) {
            while (it.hasNext()) it.next();
        }
    }

    @Test
    public void late_sample_increments_counter_and_is_dropped() throws Exception {
        run(new Feed(true));
        assertEquals("the late sample was counted once", 1, LATE.get());
        assertEquals("and not buffered: only the on-time sample of 3 h later stays", 1, BUFFERED.get());
    }

    @Test
    public void on_time_samples_leave_the_counter_at_zero() throws Exception {
        run(new Feed(false));
        assertEquals(0, LATE.get());
    }
}
