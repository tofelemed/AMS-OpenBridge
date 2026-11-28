package com.ams.flink.cplm;

import com.ams.flink.cplm.config.BackfillBundles;
import com.ams.flink.cplm.config.PropertyReaders;
import com.ams.flink.cplm.evidence.EvidencePolicy;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.operators.KeyedProcessOperator;
import org.apache.flink.streaming.api.watermark.Watermark;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.BroadcastOperatorTestHarness;
import org.apache.flink.streaming.util.KeyedOneInputStreamOperatorTestHarness;
import org.apache.flink.streaming.util.ProcessFunctionTestHarnesses;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNotNull;

/**
 * CHG-231 (final review C-I1): in the live catch-up, the backfilled samples join the live ones IN FRONT OF the Long job's
 * profile join (LongJobTopologyTest pins that wiring), so a window made only of backfilled samples is calculated under
 * the loop's own registry and bundle profile - not the class default. The scenario is the review's: loop FIC-101 has a
 * LOOP bundle (G0.coverage_min 0.90) and a registry profile override keyed by its asset; its live feed stops at 01:00,
 * the backfill brings 02:00-13:00 back, and the clock (other loops) moves on to 14:00. Its 12 h window [02:00, 14:00)
 * then holds 11 h of backfilled samples only (coverage 0.917): evaluated (G0 WARN) under its bundle's 0.90, refused
 * (G0 FAIL) under the default 0.95.
 */
public class LongBackfillProfileTest {
    private static final ObjectMapper M = new ObjectMapper();
    private static final String SITE = "hdpe";
    private static final String LOOP = "FIC-101";
    private static final String ASSET = "8a6e1f40-2c1b-4d8e-9a57-3f1c0b6d2e91";
    private static final long GRID = 5_000L;
    private static final long MIN = 60_000L;
    private static final long HOUR = 60 * MIN;
    private static final long DAY = Instant.parse("2026-11-27T00:00:00Z").toEpochMilli();
    private static final ObjectNode BUNDLE = BackfillBundles.loopBundle(SITE, LOOP, "FLOW_FAST_SELF_REG", "G0.coverage_min", 0.90);

    private static long at(int hour) {
        return DAY + hour * HOUR;
    }

    /** The registry's profile override (keyed by the loop's asset) and the loop's bundle, effective from {@code effectiveMs}. */
    private static List<String> control(long effectiveMs) {
        ObjectNode envelope = M.createObjectNode();
        envelope.put("calcInstanceId", ASSET);
        ObjectNode p = envelope.putArray("parameters").addObject();
        p.put("name", "cplm.dynamics.override");
        p.put("value", "{\"class\":\"FIC\",\"opDeadbandPct\":0.5}");
        List<String> out = new ArrayList<>();
        out.add(envelope.toString());
        out.addAll(BackfillBundles.deploy(BUNDLE, "dep-fic-101", effectiveMs));
        return out;
    }

    /** A samples-topic tuple of the loop; a backfill one adds historical and backfill_id, as ingestion writes it. */
    private static String tuple(long ts, boolean backfill) {
        int i = (int) ((ts / GRID) % 100_000);
        ObjectNode n = M.createObjectNode();
        n.put("loop_id", LOOP);
        n.put("event_ts_ms", ts);
        n.put("pv", 50 + Math.sin(i * 2 * Math.PI / 60.0) * 4);
        n.put("sp", 50.0);
        n.put("op", 40 + Math.sin(i * 2 * Math.PI / 60.0 + 0.8) * 3);
        n.put("mode", "AUTO");
        n.put("quality", "GOOD");
        n.put("loop_type", "FLOW");
        n.put("site", SITE);
        n.put("asset_uuid", ASSET);
        n.put("grid_seconds", GRID / 1000);
        if (backfill) {
            n.put("historical", true);
            n.put("backfill_id", "b-1");
        }
        return n.toString();
    }

    private static KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> longJob() throws Exception {
        KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h =
                new KeyedOneInputStreamOperatorTestHarness<>(new KeyedProcessOperator<>(
                        new CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction(new EvidencePolicy(EvidencePolicy.Mode.NONE))),
                        CplmPeerFanoutSupport::windowKey, Types.STRING);
        h.setStateBackend(new HashMapStateBackend());
        h.open();
        return h;
    }

    /**
     * The 12 h result at 14:00. {@code profiles}: the Long job's profile join every sample goes through first; null = the
     * backfilled samples skip it (the wiring before the fix), the live ones still take it.
     */
    private static CplmLongDiagnosticsResult window(BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> profiles)
            throws Exception {
        BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> live = profiles != null ? profiles : profileJoin();
        try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h = longJob()) {
            for (long ts = at(0); ts < at(1); ts += GRID) {                     // the live feed, until it goes silent
                live.processElement(CplmNormalizedSample.fromJson(tuple(ts, false)), ts);
                for (CplmNormalizedSample s : LivePathRig.drain(live)) h.processElement(new StreamRecord<>(s, ts));
                h.processWatermark(new Watermark(ts - 1));
            }
            for (long ts = at(2); ts < at(13); ts += GRID) {                    // the backfill source's records
                CplmNormalizedSample s = CplmIngestPipeline.parseBackfill(tuple(ts, true));
                if (profiles == null) {
                    h.processElement(new StreamRecord<>(s, ts));
                    continue;
                }
                profiles.processElement(s, ts);
                for (CplmNormalizedSample stamped : LivePathRig.drain(profiles)) h.processElement(new StreamRecord<>(stamped, ts));
            }
            // other loops' live feeds move the clock mark by mark (a jump would skip the marks: onTimer jumps to the clock)
            for (long w = at(1); w <= at(14); w += 15 * MIN) h.processWatermark(new Watermark(w));
            for (CplmLongDiagnosticsResult r : h.extractOutputValues()) {
                if ("12h".equals(r.windowKind) && r.windowEndMs == at(14)) return r;
            }
            return null;
        } finally {
            if (profiles == null) live.close();
        }
    }

    /** The profile join with the loop's bundle deployed a day before the data. */
    private static BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> profileJoin() throws Exception {
        return profileJoin(DAY - 24 * HOUR);
    }

    private static BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> profileJoin(long bundleEffectiveMs)
            throws Exception {
        BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = ProcessFunctionTestHarnesses.forBroadcastProcessFunction(
                new CplmParameterSetBroadcastSupport.SampleProfileBroadcastFn(LivePathRig.cfg(PropertyReaders.LONG, SITE, BackfillBundles.KEY)),
                CplmParameterSetBroadcastSupport.PROFILE_STATE);
        for (String record : control(bundleEffectiveMs)) h.processBroadcastElement(record, 0L);
        LivePathRig.requireAcks(h);
        return h;
    }

    @Test
    public void a_window_of_backfilled_samples_gets_the_loops_registry_and_bundle_profile() throws Exception {
        CplmLongDiagnosticsResult r;
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> profiles = profileJoin()) {
            r = window(profiles);
        }
        assertNotNull("FIC-101's marks keep firing while its live feed is silent", r);
        assertEquals("the window holds the 11 backfilled hours only", 11 * 720, r.sampleCount);
        assertEquals("the loop's bundle", BackfillBundles.hash(BUNDLE), r.bundleHash);
        assertEquals("the registry's override (keyed by the loop's asset)", "OVERRIDE", String.valueOf(r.profileSource));
        assertEquals("coverage 0.917 is above the bundle's G0.coverage_min 0.90 (below the 0.98 pass level)", "WARN",
                r.alignedShort.gate0Status);
    }

    @Test
    public void without_the_profile_join_the_same_window_falls_back_to_the_class_default() throws Exception {
        CplmLongDiagnosticsResult r = window(null);
        assertNotNull(r);
        assertEquals(11 * 720, r.sampleCount);
        assertNotEquals("no bundle", BackfillBundles.hash(BUNDLE), r.bundleHash);
        assertNotEquals("no registry override", "OVERRIDE", String.valueOf(r.profileSource));
        assertEquals("the default coverage minimum 0.95 refuses 0.917", "FAIL", r.alignedShort.gate0Status);
    }

    /**
     * The profile join caches a loop's selection; a backfilled sample decides at an older time than the live ones, so a
     * selection cached for a later time must not be reused for it: the bundle in force at the sample's own time applies.
     */
    @Test
    public void a_backfilled_sample_before_a_bundle_never_reuses_the_later_cached_selection() throws Exception {
        String bundle = BackfillBundles.hash(BUNDLE);
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> profiles = profileJoin(at(6))) {
            assertEquals("a live sample after 06:00: the bundle", bundle, stamped(profiles, tuple(at(10), false)).bundleHash);
            assertNotEquals("a backfilled sample of 03:00: no bundle was in force yet", bundle,
                    stamped(profiles, tuple(at(3), true)).bundleHash);
            assertEquals("the next live sample: the bundle again", bundle, stamped(profiles, tuple(at(10) + GRID, false)).bundleHash);
        }
    }

    private static CplmLoopDynamicsProfile stamped(BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> profiles,
                                                   String json) throws Exception {
        CplmNormalizedSample s = json.contains("\"historical\"") ? CplmIngestPipeline.parseBackfill(json) : CplmNormalizedSample.fromJson(json);
        profiles.processElement(s, s.eventTsMs);
        List<CplmNormalizedSample> out = LivePathRig.drain(profiles);
        assertEquals(1, out.size());
        return out.get(0).resolvedProfile;
    }
}
