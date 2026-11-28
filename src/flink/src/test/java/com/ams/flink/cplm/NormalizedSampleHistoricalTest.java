package com.ams.flink.cplm;

import org.junit.Test;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/** CHG-231: the backfill marker on a sample. */
public class NormalizedSampleHistoricalTest {
    private static final String BASE =
            "\"loop_id\":\"L1\",\"event_ts_ms\":1000,\"pv\":1.0,\"sp\":1.0,\"op\":10.0,\"quality\":\"GOOD\"";

    @Test
    public void historical_flag_parsed_default_false() {
        assertFalse(CplmNormalizedSample.fromJson("{" + BASE + "}").historical);
        CplmNormalizedSample h = CplmNormalizedSample.fromJson(
                "{" + BASE + ",\"historical\":true,\"backfill_id\":\"b-1\"}");
        assertTrue(h.isValid);
        assertTrue(h.historical);
        assertFalse(CplmNormalizedSample.fromJson("{" + BASE + ",\"historical\":false}").historical);
    }

    @Test
    public void backfill_record_without_the_field_comes_out_historical() {
        CplmNormalizedSample s = CplmIngestPipeline.parseBackfill("{" + BASE + "}");
        assertTrue(s.isValid);
        assertTrue(s.historical);
    }
}
