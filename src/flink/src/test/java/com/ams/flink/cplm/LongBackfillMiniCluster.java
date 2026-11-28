package com.ams.flink.cplm;

import com.ams.flink.cplm.evidence.EvidencePolicy;
import org.apache.flink.api.common.eventtime.SerializableTimestampAssigner;
import org.apache.flink.api.common.eventtime.WatermarkStrategy;
import org.apache.flink.api.common.functions.MapFunction;
import org.apache.flink.api.connector.source.lib.NumberSequenceSource;
import org.apache.flink.core.execution.JobClient;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.streaming.api.datastream.DataStream;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.apache.flink.streaming.api.functions.KeyedProcessFunction;
import org.apache.flink.streaming.api.functions.sink.SinkFunction;
import org.apache.flink.util.Collector;

import java.time.Duration;
import java.util.Locale;
import java.util.concurrent.ConcurrentLinkedQueue;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicLong;
import java.util.function.Predicate;

/**
 * CHG-231: the Long job's two sample inputs on a Flink MiniCluster. A live feed (loop L1, 5 s grid, bounded
 * out-of-orderness at the source) moves the clock; a backfill feed on the production {@link AlwaysIdleWatermarks}
 * generator, parsed through {@link CplmIngestPipeline#parseBackfill}, is unioned in front of the real process function.
 * ({@code CplmLongDiagnosticsStreamJob.build} joins it in front of the profile join and the peer fan-out - pinned by
 * LongJobTopologyTest, the profile step by LongBackfillProfileTest; this rig leaves both out.) Both feeds are
 * throttled so the backfill is still emitting while the live clock moves; every emitted mark is collected as
 * {@code loop|kind|windowEnd|sampleCount}.
 */
final class LongBackfillMiniCluster {
    static final long GRID = LongBackfillCatchUpTest.GRID;
    static final ConcurrentLinkedQueue<String> MARKS = new ConcurrentLinkedQueue<>();
    /** Backfill records handed to the job (counted in the source's chained map). */
    static final AtomicLong BACKFILL_SENT = new AtomicLong();
    /** Backfilled samples the keyed process received, and the operator's clock when the last one arrived ({@link Probe}). */
    static final AtomicLong HIST_SEEN = new AtomicLong();
    static final AtomicLong WM_AT_LAST_HIST = new AtomicLong(Long.MIN_VALUE);

    private LongBackfillMiniCluster() {
    }

    static void reset() {
        MARKS.clear();
        BACKFILL_SENT.set(0);
        HIST_SEEN.set(0);
        WM_AT_LAST_HIST.set(Long.MIN_VALUE);
    }

    /** Record n of a feed: {@code t0 + (n mod period) x 5 s}. */
    static final class FeedTime implements SerializableTimestampAssigner<Long> {
        private final long t0;
        private final long period;

        FeedTime(long t0, long period) {
            this.t0 = t0;
            this.period = period;
        }

        @Override
        public long extractTimestamp(Long n, long recordTs) {
            return t0 + (n % period) * GRID;
        }
    }

    /** Sample n of a feed: a live tuple, or the backfill topic's JSON read the way the backfill source reads it. */
    static final class Feed implements MapFunction<Long, CplmNormalizedSample> {
        private final String loop;
        private final FeedTime time;
        private final boolean backfill;
        private final long sleepMs;
        private final long waitForBackfill;

        Feed(String loop, FeedTime time, boolean backfill, long sleepMs, long waitForBackfill) {
            this.loop = loop;
            this.time = time;
            this.backfill = backfill;
            this.sleepMs = sleepMs;
            this.waitForBackfill = waitForBackfill;
        }

        @Override
        public CplmNormalizedSample map(Long n) throws Exception {
            while (BACKFILL_SENT.get() < waitForBackfill) Thread.sleep(5);
            Thread.sleep(sleepMs);
            long ts = time.extractTimestamp(n, 0L);
            if (!backfill) return LongBackfillCatchUpTest.sample(loop, ts, false);
            BACKFILL_SENT.incrementAndGet();
            return CplmIngestPipeline.parseBackfill(json(loop, ts));
        }
    }

    /** A backfill-topic record (the live tuple plus historical and backfill_id). */
    static String json(String loop, long ts) {
        CplmNormalizedSample s = LongBackfillCatchUpTest.sample(loop, ts, true);
        return String.format(Locale.ROOT, "{\"loop_id\":\"%s\",\"event_ts_ms\":%d,\"pv\":%.4f,\"sp\":%.4f,\"op\":%.4f,"
                + "\"mode\":\"AUTO\",\"quality\":\"GOOD\",\"site\":\"hdpe\",\"grid_seconds\":5,"
                + "\"historical\":true,\"backfill_id\":\"b-1\"}", loop, ts, s.pv, s.sp, s.op);
    }

    static final class MarkLine implements MapFunction<CplmLongDiagnosticsResult, String> {
        @Override
        public String map(CplmLongDiagnosticsResult r) {
            return r.loopId + "|" + r.windowKind + "|" + r.windowEndMs + "|" + r.sampleCount;
        }
    }

    static final class Collect implements SinkFunction<String> {
        @Override
        public void invoke(String value, Context context) {
            MARKS.add(value);
        }
    }

    /** The real Long process function, also noting each backfilled sample it received and the clock at that moment. */
    static final class Probe extends CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction {
        Probe() {
            super(new EvidencePolicy(EvidencePolicy.Mode.NONE));
        }

        @Override
        public void processElement(CplmNormalizedSample s, Context ctx, Collector<CplmLongDiagnosticsResult> out) throws Exception {
            super.processElement(s, ctx, out);
            if (s.historical) {
                WM_AT_LAST_HIST.set(ctx.timerService().currentWatermark());
                HIST_SEEN.incrementAndGet();
            }
        }
    }

    /**
     * Starts the job: live L1 from {@code liveT0} without end (it waits for {@code liveWaitsFor} backfill records first),
     * and {@code backfillCount} backfill records for {@code backfillLoop} from {@code backfillT0}, cycling every
     * {@code backfillPeriod} records.
     */
    static JobClient start(String backfillLoop, long backfillCount, long backfillT0, long backfillPeriod,
                           long liveT0, long liveWaitsFor,
                           KeyedProcessFunction<String, CplmNormalizedSample, CplmLongDiagnosticsResult> fn) throws Exception {
        StreamExecutionEnvironment env = StreamExecutionEnvironment.createLocalEnvironment(1);
        env.setStateBackend(new HashMapStateBackend());
        FeedTime liveTime = new FeedTime(liveT0, Long.MAX_VALUE);
        DataStream<CplmNormalizedSample> live = env.fromSource(new NumberSequenceSource(0, Long.MAX_VALUE - 1),
                        WatermarkStrategy.<Long>forBoundedOutOfOrderness(Duration.ZERO).withTimestampAssigner(liveTime), "live")
                .map(new Feed(LongBackfillCatchUpTest.L1, liveTime, false, 1, liveWaitsFor)).name("live-samples");
        FeedTime backfillTime = new FeedTime(backfillT0, backfillPeriod);
        DataStream<CplmNormalizedSample> backfill = env.fromSource(new NumberSequenceSource(0, backfillCount - 1),
                        WatermarkStrategy.<Long>forGenerator(c -> new AlwaysIdleWatermarks<>()).withTimestampAssigner(backfillTime),
                        "backfill")
                .map(new Feed(backfillLoop, backfillTime, true, 2, 0)).name("backfill-samples");
        live.union(backfill)
                .keyBy(CplmPeerFanoutSupport::windowKey)
                .process(fn)
                .map(new MarkLine())
                .addSink(new Collect());
        return env.executeAsync("long-backfill-catch-up");
    }

    /** The first collected mark matching {@code test}, waiting up to {@code timeoutMs}; null when none came. */
    static String awaitMark(Predicate<String[]> test, long timeoutMs) throws InterruptedException {
        long deadline = System.currentTimeMillis() + timeoutMs;
        do {
            for (String m : MARKS) if (test.test(m.split("\\|"))) return m;
            Thread.sleep(20);
        } while (System.currentTimeMillis() < deadline);
        return null;
    }

    /** Whether {@code counter} reached {@code target} within {@code timeoutMs}. */
    static boolean await(AtomicLong counter, long target, long timeoutMs) throws InterruptedException {
        long deadline = System.currentTimeMillis() + timeoutMs;
        while (counter.get() < target) {
            if (System.currentTimeMillis() > deadline) return false;
            Thread.sleep(10);
        }
        return true;
    }

    static void stop(JobClient job) throws Exception {
        job.cancel().get(30, TimeUnit.SECONDS);
        try {
            job.getJobExecutionResult().get(30, TimeUnit.SECONDS);
        } catch (Exception cancelled) {
            // a cancelled job ends exceptionally; the MiniCluster shuts down with it
        }
    }
}
