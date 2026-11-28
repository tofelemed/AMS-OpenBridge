package com.ams.flink.cplm;

import org.apache.flink.api.common.eventtime.WatermarkGenerator;
import org.apache.flink.api.common.eventtime.WatermarkOutput;
import org.apache.flink.api.common.eventtime.WatermarkStrategy;

/**
 * CHG-231: a watermark generator that keeps its input out of the operator's clock for good.
 *
 * <p>An operator's time is the minimum of its inputs. {@code noWatermarks().withIdleness()} turns idle
 * only after a quiet period, so a long backfill burst would hold the Long job's clock; once released the
 * clock would jump and the skip-ahead would skip live marks. This generator calls {@code markIdle()} on
 * every periodic emit and never emits a watermark, so the records flow while the input never counts.
 */
public final class AlwaysIdleWatermarks<T> implements WatermarkGenerator<T> {

    @Override
    public void onEvent(T event, long eventTimestamp, WatermarkOutput output) {
        // records keep their event time (assigned separately); they never move the clock
    }

    @Override
    public void onPeriodicEmit(WatermarkOutput output) {
        output.markIdle();
    }

    /** The always-idle strategy for raw sample JSON; event time is read off the record like the live source. */
    public static WatermarkStrategy<String> strategy() {
        return new WatermarkStrategy<String>() {
            @Override
            public WatermarkGenerator<String> createWatermarkGenerator(
                    org.apache.flink.api.common.eventtime.WatermarkGeneratorSupplier.Context context) {
                return new AlwaysIdleWatermarks<String>();
            }
        }.withTimestampAssigner((raw, recordTs) -> CplmIngestPipeline.eventTsOf(raw, recordTs));
    }
}
