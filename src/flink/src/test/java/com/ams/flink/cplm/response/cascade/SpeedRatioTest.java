package com.ams.flink.cplm.response.cascade;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-292 (loop types Phase 3, items 3.3 and 3.4): the model-based speed ratio - effective times, inner model first, the
 * not-resolvable rule when the samples are too slow, the Phase 2 bands - and the pair stage's record (one per change of the
 * two models, deterministic id, contract keys).
 */
public class SpeedRatioTest {
    private static final ObjectMapper M = new ObjectMapper();

    static PairModelNote note(String role, String loop, String event, double theta, double tau, double grid, String state, long t0) {
        PairModelNote n = new PairModelNote();
        n.structureId = "7f1c";
        n.role = role;
        n.loopId = loop;
        n.partnerLoopId = "SLAVE".equals(role) ? "TIC1" : "FIC1";
        n.eventId = event;
        n.methodRunId = "run-" + event;
        n.modelState = state;
        n.family = "FOPDT";
        n.pathId = "SLAVE".equals(role) ? "VP_TO_PV" : "SLAVE_SP_TO_PV";       // CHG-446: the two kinds the ratio combines
        n.deadTimeS = theta;
        n.timeConstantS = tau;
        n.sampleGridS = grid;
        n.t0Ms = t0;
        n.tEndMs = t0 + 600_000;
        return n;
    }

    static PairModelNote inner(double theta, double tau, double grid) {
        return note("SLAVE", "FIC1", "e-in", theta, tau, grid, "VALIDATED", 1_000);
    }

    static PairModelNote outer(double theta, double tau, double grid) {
        return note("MASTER", "TIC1", "e-out", theta, tau, grid, "VALIDATED", 2_000);
    }

    @Test
    public void theRatioIsTheOuterEffectiveTimeOverTheInner() {
        SpeedRatio r = SpeedRatio.of(inner(1, 6, 1), outer(10, 120, 1));
        assertEquals(130.0 / 7.0, r.ratio, 1e-9);
        assertEquals("GOOD", r.state);
        assertNull(r.reason);
        assertEquals("DEAD_TIME_PLUS_LAGS", r.innerBasis);
        assertEquals(7.0, r.innerTimeS, 1e-12);
        assertEquals(130.0, r.outerTimeS, 1e-12);
    }

    @Test
    public void theBandsAreThePhase2Defaults() {
        assertEquals("POOR", SpeedRatio.band(3.0));
        assertEquals("POOR", SpeedRatio.band(1.5));
        assertEquals("ACCEPTABLE", SpeedRatio.band(3.5));
        assertEquals("GOOD", SpeedRatio.band(4.0));
        assertEquals("GOOD", SpeedRatio.band(12));
        assertEquals("POOR", SpeedRatio.of(inner(2, 18, 1), outer(10, 40, 1)).state);         // 50 / 20 = 2.5
    }

    @Test
    public void theInnerModelComesFirst() {
        SpeedRatio r = SpeedRatio.of(null, outer(10, 120, 1));
        assertEquals("NOT_RESOLVABLE", r.state);
        assertEquals("INNER_MODEL_MISSING", r.reason);
        assertTrue(Double.isNaN(r.ratio));
        assertEquals("OUTER_MODEL_MISSING", SpeedRatio.of(inner(1, 6, 1), null).reason);
    }

    @Test
    public void slowSamplesMakeTheRatioNotResolvable() {
        // inner effective time 7 s on a 5 s grid: shorter than 3 intervals - only a lower bound on the ratio
        SpeedRatio r = SpeedRatio.of(inner(1, 6, 5), outer(10, 120, 5));
        assertEquals("NOT_RESOLVABLE", r.state);
        assertEquals("SAMPLES_TOO_SLOW", r.reason);
        assertTrue(Double.isNaN(r.ratio));
        assertEquals(130.0 / 15.0, r.lowerBound, 1e-9);
        // the outer model too short for its own grid: nothing at all
        SpeedRatio o = SpeedRatio.of(inner(1, 6, 1), outer(2, 3, 5));
        assertEquals("SAMPLES_TOO_SLOW", o.reason);
        assertTrue(Double.isNaN(o.lowerBound));
        // exactly 3 intervals resolves; an unknown grid does not block
        assertEquals("GOOD", SpeedRatio.of(inner(0, 15, 5), outer(10, 120, 5)).state);
        assertEquals("GOOD", SpeedRatio.of(inner(1, 6, Double.NaN), outer(10, 120, Double.NaN)).state);
    }

    @Test
    public void anIntegratingModelUsesItsObservedClosedLoopTime() {
        PairModelNote level = outer(5, Double.NaN, 1);
        level.integrating = true;
        assertEquals("INTEGRATING_WITHOUT_T63", SpeedRatio.of(inner(1, 6, 1), level).reason);
        level.t63S = 140;
        SpeedRatio r = SpeedRatio.of(inner(1, 6, 1), level);
        assertEquals(20.0, r.ratio, 1e-9);
        assertEquals("CLOSED_LOOP_T63", r.outerBasis);
        PairModelNote none = inner(Double.NaN, Double.NaN, 1);
        assertEquals("NO_EFFECTIVE_TIME", SpeedRatio.of(none, outer(10, 120, 1)).reason);
    }

    @Test
    public void thePairStageSendsOneRecordPerChangeOfItsModels() throws Exception {
        PairModelNote in = inner(1, 6, 1), out = outer(10, 120, 1);
        String first = PairResponseFunction.next("7f1c", null, out, null);
        JsonNode a = M.readTree(first);
        assertEquals("CASCADE_PAIR_RESPONSE", a.path("record_kind").asText());
        assertEquals("INNER_MODEL_MISSING", a.path("speed_ratio_reason").asText());
        assertTrue(a.path("inner").isNull());
        assertEquals("TIC1", a.path("loop_id").asText());
        assertEquals("FIC1", a.path("slave_loop_id").asText());
        String key = PairResponseFunction.key(null, out);
        assertNull("the same models again: nothing new", PairResponseFunction.next("7f1c", null, out, key));
        JsonNode b = M.readTree(PairResponseFunction.next("7f1c", in, out, key));
        assertEquals("GOOD", b.path("speed_ratio_state").asText());
        assertEquals("MODEL", b.path("speed_ratio_basis").asText());
        assertEquals(130.0 / 7.0, b.path("speed_ratio").asDouble(), 1e-9);
        assertEquals(7.0, b.path("inner").path("effective_time_s").asDouble(), 1e-12);
        assertEquals("e-out", b.path("outer").path("event_id").asText());
        assertEquals(4.0, b.path("thresholds").path("good").asDouble(), 0);
        assertEquals(in.tEndMs > out.tEndMs ? in.tEndMs : out.tEndMs, b.path("computed_at_ms").asLong());
        assertNotEquals(a.path("pair_record_id").asText(), b.path("pair_record_id").asText());
        assertEquals("deterministic id", PairResponseRecord.id("7f1c", in, out), b.path("pair_record_id").asText());
        for (String k : new String[] {"pair_record_id", "structure_id", "master_loop_id", "speed_ratio", "ratio_lower_bound",
                "computed_at_ms", "purpose", "method_id", "contract_version"}) {
            assertTrue(k, b.has(k));
        }
    }

    @Test
    public void aValidatedModelWinsOverANewerCandidate() {
        PairResponseFunction.Slot s = new PairResponseFunction.Slot();
        PairModelNote v = note("SLAVE", "FIC1", "v1", 1, 6, 1, "VALIDATED", 1_000);
        PairModelNote c = note("SLAVE", "FIC1", "c1", 1, 9, 1, "CANDIDATE", 5_000);
        assertTrue(s.offer(c));
        assertEquals("c1", s.best().eventId);
        assertTrue(s.offer(v));
        assertEquals("v1", s.best().eventId);
        assertTrue(s.offer(note("SLAVE", "FIC1", "c2", 1, 9, 1, "CANDIDATE", 9_000)));
        assertEquals("a validated model stays the pair's", "v1", s.best().eventId);
        assertFalse("a re-delivered note changes nothing", s.offer(v));
        assertFalse("an older model never replaces a newer one", s.offer(note("SLAVE", "FIC1", "v0", 1, 6, 1, "VALIDATED", 500)));
        assertTrue(s.offer(note("SLAVE", "FIC1", "v2", 1, 7, 1, "VALIDATED", 6_000)));
        assertEquals("v2", s.best().eventId);
    }
}
