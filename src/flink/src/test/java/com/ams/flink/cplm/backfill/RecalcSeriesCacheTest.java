package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.CplmParameterUpdateReader;
import org.apache.flink.api.java.utils.ParameterTool;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.concurrent.atomic.AtomicInteger;

import static com.ams.flink.cplm.backfill.GoldenDay.FIRST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.LAST_MARK;
import static com.ams.flink.cplm.backfill.GoldenDay.READ_FROM;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotSame;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

/** CHG-239 (Task 3.6): the bounded series cache (bound, LRU, no shared samples) and the loop grouping. */
public class RecalcSeriesCacheTest {
    private static List<CplmNormalizedSample> series(String loop, int n) {
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (int k = 0; k < n; k++) {
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.loopId = loop;
            s.eventTsMs = 1_000L * k;
            s.pv = k;
            out.add(s);
        }
        return out;
    }

    @Test
    public void cache_never_holds_more_than_its_bound_and_evicts_the_least_recently_used() throws Exception {
        RecalcSeriesCache cache = new RecalcSeriesCache(2);
        AtomicInteger loads = new AtomicInteger();
        for (String id : Arrays.asList("A", "B", "A", "C", "D", "C")) {
            cache.get(id, () -> { loads.incrementAndGet(); return series(id, 3); });
            assertTrue("held " + cache.size(), cache.size() <= 2);
        }
        // A miss, B miss, A hit, C miss (evicts B), D miss (evicts A), C hit
        assertEquals(4, loads.get());
        assertEquals(2, cache.hits());
        assertEquals(4, cache.misses());
        cache.get("A", () -> { loads.incrementAndGet(); return series("A", 3); });
        assertEquals("A was evicted: read again", 5, loads.get());
        cache.clear();
        assertEquals(0, cache.size());
    }

    @Test
    public void cache_off_reads_every_time_and_keeps_nothing() throws Exception {
        RecalcSeriesCache cache = new RecalcSeriesCache(0);
        AtomicInteger loads = new AtomicInteger();
        List<CplmNormalizedSample> first = cache.get("A", () -> { loads.incrementAndGet(); return series("A", 3); });
        List<CplmNormalizedSample> second = cache.get("A", () -> { loads.incrementAndGet(); return series("A", 3); });
        assertEquals(2, loads.get());
        assertEquals(0, cache.size());
        assertEquals(0, cache.hits());
        assertEquals(2, cache.misses());
        assertNotSame(first, second);
    }

    @Test
    public void a_failed_read_keeps_nothing() throws Exception {
        RecalcSeriesCache cache = new RecalcSeriesCache(2);
        try {
            cache.get("A", () -> { throw new IllegalStateException("row limit"); });
            fail("the read failure must reach the caller");
        } catch (IllegalStateException expected) {
            assertEquals(0, cache.size());
        }
    }

    @Test
    public void mutating_a_handed_out_series_never_reaches_the_next_reader() throws Exception {
        RecalcSeriesCache cache = new RecalcSeriesCache(2);
        List<CplmNormalizedSample> first = cache.get("A", () -> series("A", 3));     // the miss
        List<CplmNormalizedSample> second = cache.get("A", () -> series("A", 3));    // the hit: a copy
        for (List<CplmNormalizedSample> used : Arrays.asList(first, second)) {
            for (CplmNormalizedSample s : used) {                                    // what RecalcWalk.run / memory stamp
                s.site = "stamped";
                s.assetUuid = "asset";
                s.gridSeconds = 99;
                s.peerOfLoopId = "B";
                s.configuredPeers = Collections.singletonList("B");
                s.relationshipRevision = 7;
                s.pv = -1;
            }
        }
        List<CplmNormalizedSample> third = cache.get("A", () -> { throw new AssertionError("must be a hit"); });
        assertEquals(3, third.size());
        for (int k = 0; k < 3; k++) {
            CplmNormalizedSample s = third.get(k);
            assertNull(s.site);
            assertNull(s.assetUuid);
            assertEquals(0, s.gridSeconds);
            assertNull(s.peerOfLoopId);
            assertNull(s.configuredPeers);
            assertEquals(0, s.relationshipRevision);
            assertEquals(k, s.pv, 0.0);
        }
        assertNotSame(second.get(0), third.get(0));
    }

    @Test
    public void copyOf_keeps_every_field_the_read_set() {
        CplmNormalizedSample s = series("A", 1).get(0);
        s.ingestTsMs = 5; s.sp = 2; s.op = 3; s.vp = 4.0; s.p = 1.0; s.i = 2.0; s.d = 3.0; s.mode = "AUT"; s.quality = "GOOD";
        s.isValid = false; s.historical = true; s.invalidReason = "X"; s.loopType = "FLOW"; s.assetUuid = "u"; s.site = "hdpe";
        s.dynamicClassOverride = "C"; s.schemaVersion = "1.1"; s.bindingRevision = 9; s.gridSeconds = 10;
        CplmNormalizedSample c = RecalcSeriesCache.copyOf(s);
        assertNotSame(s, c);
        assertEquals(s.loopId, c.loopId);
        assertEquals(s.eventTsMs, c.eventTsMs);
        assertEquals(5, c.ingestTsMs);
        assertEquals(2, c.sp, 0.0);
        assertEquals(3, c.op, 0.0);
        assertEquals(4.0, c.vp, 0.0);
        assertEquals(1.0, c.p, 0.0);
        assertEquals(2.0, c.i, 0.0);
        assertEquals(3.0, c.d, 0.0);
        assertEquals("AUT", c.mode);
        assertEquals("GOOD", c.quality);
        assertEquals(false, c.isValid);
        assertEquals(true, c.historical);
        assertEquals("X", c.invalidReason);
        assertEquals("FLOW", c.loopType);
        assertEquals("u", c.assetUuid);
        assertEquals("hdpe", c.site);
        assertEquals("C", c.dynamicClassOverride);
        assertEquals("1.1", c.schemaVersion);
        assertEquals(9, c.bindingRevision);
        assertEquals(10, c.gridSeconds);
    }

    @Test
    public void grouping_joins_linked_loops_of_the_run_and_names_the_component_by_its_smallest_loop() throws Exception {
        List<String> loops = Arrays.asList("LIC-404", "PIC-202", "FIC-101", "LIC-303");
        RecalcPlan plan = RecalcPlan.fromArgs(ParameterTool.fromArgs(GoldenDay.args("11111111-1111-1111-1111-111111111111", loops,
                false, READ_FROM, FIRST_MARK, LAST_MARK, null)), Collections.emptyMap());
        Map<String, String> c = RecalcGrouping.components(plan, CplmParameterUpdateReader.lookupFrom(RecalcPeerReuseTest.registry()));
        assertEquals("FIC-101", c.get("FIC-101"));
        assertEquals("FIC-101", c.get("PIC-202"));
        assertEquals("a loop whose only peer is outside the run is alone", "LIC-303", c.get("LIC-303"));
        assertEquals("a loop without links is alone", "LIC-404", c.get("LIC-404"));
        RecalcGrouping.ComponentNumber route = new RecalcGrouping.ComponentNumber(RecalcGrouping.numbers(c));
        assertEquals("one routing number for the component", route.getKey("FIC-101"), route.getKey("PIC-202"));
    }
}
