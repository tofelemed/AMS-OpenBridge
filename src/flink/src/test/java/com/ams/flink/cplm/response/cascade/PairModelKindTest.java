package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.response.G12Result;
import com.ams.flink.cplm.response.model.Quantity;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-446 (lab run 6, 20 Dec 2026, cascade-sp-steps): the pair published a POOR speed ratio of 1.26 from an inner model with
 * dead time 582.5 s on a 605 s window and an outer one with 316.5 s on a 235 s window - two fits at the edge of their windows.
 * The pair stage now combines only the documented kinds (inner: the slave's own output to its PV; outer: the master's PV
 * against the slave set point) and no model whose dead time reaches half its event window; each refusal is named.
 */
public class PairModelKindTest {
    private static final ObjectMapper M = new ObjectMapper();

    /** A model note; {@code windowS} = the event's window (t0 to end), 0 = unknown. */
    static PairModelNote note(String role, String path, double theta, double tau, double grid, double windowS) {
        PairModelNote n = new PairModelNote();
        n.structureId = "66d8";
        n.role = role;
        n.loopId = "SLAVE".equals(role) ? "LTA_FIC10102" : "LTA_TIC10101";
        n.partnerLoopId = "SLAVE".equals(role) ? "LTA_TIC10101" : "LTA_FIC10102";
        n.eventId = role + "-" + theta;
        n.methodRunId = "run-" + n.eventId;
        n.modelState = "CANDIDATE";
        n.family = "FOPDT";
        n.pathId = path;
        n.deadTimeS = theta;
        n.timeConstantS = tau;
        n.sampleGridS = grid;
        n.t0Ms = 1_797_766_980_720L;
        n.tEndMs = n.t0Ms + (long) (windowS * 1000);
        return n;
    }

    @Test
    public void theLabRun6EdgeModelsGiveNoRatio() throws Exception {
        PairModelNote inner = note("SLAVE", "VP_TO_PV", 582.5, 34.94, 5, 605);
        PairModelNote outer = note("MASTER", "SLAVE_SP_TO_PV", 316.51, 461.29, 5, 235);
        SpeedRatio r = SpeedRatio.of(inner, outer);
        assertEquals("not the false POOR 1.26", "NOT_RESOLVABLE", r.state);
        assertEquals(SpeedRatio.INNER_NOT_IDENTIFIED, r.reason);
        assertTrue(Double.isNaN(r.ratio));

        // the inner model right (the replay's truth: dead time 0.75 s, lag 2.9 s), the outer still at its edge
        PairModelNote fastInner = note("SLAVE", "VP_TO_PV", 0.75, 2.9, 5, 605);
        assertEquals(SpeedRatio.OUTER_NOT_IDENTIFIED, SpeedRatio.of(fastInner, outer).reason);

        // both right (outer dead time 17 s, lag 88 s): the slave is faster than three 5 s samples - only a lower bound
        SpeedRatio ok = SpeedRatio.of(fastInner, note("MASTER", "SLAVE_SP_TO_PV", 17, 88, 5, 235));
        assertEquals("NOT_RESOLVABLE", ok.state);
        assertEquals("SAMPLES_TOO_SLOW", ok.reason);
        assertEquals(105.0 / 15.0, ok.lowerBound, 1e-9);

        JsonNode rec = M.readTree(PairResponseFunction.next("66d8", inner, outer, null));
        assertEquals("INNER_MODEL_NOT_IDENTIFIED", rec.path("speed_ratio_reason").asText());
        assertTrue(rec.path("speed_ratio").isNull());
        assertEquals("VP_TO_PV", rec.path("inner").path("path_id").asText());
        assertEquals("SLAVE_SP_TO_PV", rec.path("outer").path("path_id").asText());
    }

    @Test
    public void onlyTheDocumentedModelKindsAreCombined() {
        PairModelNote outer = note("MASTER", "SLAVE_SP_TO_PV", 10, 120, 1, 600);
        for (String own : new String[] {"OP_TO_PV", "VP_TO_PV", "EXOGENOUS_TEST"}) {
            SpeedRatio r = SpeedRatio.of(note("SLAVE", own, 1, 6, 1, 600), outer);
            assertNull(own + ": " + r.reason, r.reason);
            assertEquals(130.0 / 7.0, r.ratio, 1e-9);
        }
        for (String other : new String[] {"SLAVE_SP_TO_PV", "SP_TO_PV", null, ""}) {
            assertEquals(String.valueOf(other), SpeedRatio.INNER_KIND_MISMATCH, SpeedRatio.of(note("SLAVE", other, 1, 6, 1, 600), outer).reason);
        }
        PairModelNote inner = note("SLAVE", "VP_TO_PV", 1, 6, 1, 600);
        assertEquals(SpeedRatio.OUTER_KIND_MISMATCH, SpeedRatio.of(inner, note("MASTER", "OP_TO_PV", 10, 120, 1, 600)).reason);
        assertEquals(SpeedRatio.OUTER_KIND_MISMATCH, SpeedRatio.of(inner, note("MASTER", null, 10, 120, 1, 600)).reason);
        assertEquals("inner first, as before", "INNER_MODEL_MISSING", SpeedRatio.of(null, outer).reason);
        assertEquals("OUTER_MODEL_MISSING", SpeedRatio.of(inner, null).reason);
    }

    @Test
    public void aDeadTimeOfHalfTheWindowIsTheEdge() {
        PairModelNote outer = note("MASTER", "SLAVE_SP_TO_PV", 10, 120, 1, 600);
        assertEquals(SpeedRatio.INNER_NOT_IDENTIFIED, SpeedRatio.of(note("SLAVE", "VP_TO_PV", 50, 6, 1, 100), outer).reason);
        assertNull(SpeedRatio.of(note("SLAVE", "VP_TO_PV", 49, 6, 1, 100), outer).reason);
        assertNull("an unknown window does not block", SpeedRatio.of(note("SLAVE", "VP_TO_PV", 50, 6, 1, 0), outer).reason);
        assertEquals(SpeedRatio.OUTER_NOT_IDENTIFIED,
                SpeedRatio.of(note("SLAVE", "VP_TO_PV", 1, 6, 1, 600), note("MASTER", "SLAVE_SP_TO_PV", 300, 120, 1, 600)).reason);
    }

    @Test
    public void aSlaveTooFastForItsSamplesGivesALowerBound() throws Exception {
        // CHG-445 on run 6: the slave's windows end with no model, reason RESPONSE_FASTER_THAN_SAMPLES (truth: 3.7 s on a 5 s grid)
        PairModelNote fast = note("SLAVE", "VP_TO_PV", Double.NaN, Double.NaN, 5, 605);
        fast.modelState = "NONE";
        fast.fasterThanSamples = true;
        PairModelNote outer = note("MASTER", "SLAVE_SP_TO_PV", 17, 88, 5, 235);
        SpeedRatio r = SpeedRatio.of(fast, outer);
        assertEquals("NOT_RESOLVABLE", r.state);
        assertEquals("not INNER_MODEL_MISSING", "SAMPLES_TOO_SLOW", r.reason);
        assertEquals("outer / (3 x 5 s)", 105.0 / 15.0, r.lowerBound, 1e-9);
        assertTrue(Double.isNaN(r.ratio));
        assertEquals("the outer model is still checked first", SpeedRatio.OUTER_NOT_IDENTIFIED,
                SpeedRatio.of(fast, note("MASTER", "SLAVE_SP_TO_PV", 316.5, 461.3, 5, 235)).reason);
        assertEquals("OUTER_MODEL_MISSING", SpeedRatio.of(fast, null).reason);
        PairModelNote fastOuter = note("MASTER", "SLAVE_SP_TO_PV", Double.NaN, Double.NaN, 5, 235);
        fastOuter.fasterThanSamples = true;
        SpeedRatio none = SpeedRatio.of(note("SLAVE", "VP_TO_PV", 1, 6, 1, 600), fastOuter);
        assertEquals("SAMPLES_TOO_SLOW", none.reason);
        assertTrue("a too-fast outer loop bounds nothing", Double.isNaN(none.lowerBound));

        JsonNode rec = M.readTree(PairResponseFunction.next("66d8", fast, outer, null));
        assertEquals("SAMPLES_TOO_SLOW", rec.path("speed_ratio_reason").asText());
        assertEquals(7.0, rec.path("ratio_lower_bound").asDouble(), 1e-9);
        assertTrue(rec.path("inner").path("faster_than_samples").asBoolean());
        assertTrue("absent on a model", rec.path("outer").path("faster_than_samples").isMissingNode());
    }

    static G12Result noModel(String reason, String evaluationState) {
        G12Result g = G12Result.empty("LTA_FIC10102", "VP_TO_PV");
        g.eventId = "w1";
        g.evaluationState = evaluationState;
        g.subgates.get("A").outputs.put("sample_grid_s", 5.0);
        g.subgates.get("D").state = "NOT_ESTIMATED";
        g.subgates.get("D").outputs.put("reason", reason);
        return g;
    }

    @Test
    public void onlyAnUncensoredFasterThanSamplesResultBecomesANoteWithoutAModel() {
        PairModelNote n = PairModelNote.of(noModel(PairModelNote.FASTER_THAN_SAMPLES, "EVALUATED"), "66d8", "SLAVE", "LTA_TIC10101");
        assertTrue(n.fasterThanSamples);
        assertEquals("NONE", n.modelState);
        assertEquals(5.0, n.sampleGridS, 0);
        assertTrue(Double.isNaN(n.deadTimeS));
        assertNull("censored", PairModelNote.of(noModel(PairModelNote.FASTER_THAN_SAMPLES, "CENSORED"), "66d8", "SLAVE", "LTA_TIC10101"));
        assertNull("another no-model reason", PairModelNote.of(noModel("NOT_FIRST_ORDER_FORM", "EVALUATED"), "66d8", "SLAVE", "LTA_TIC10101"));
    }

    @Test
    public void theNoteCarriesTheResultsPath() {
        G12Result g = G12Result.empty("LTA_FIC10102", "VP_TO_PV");
        g.eventId = "e1";
        g.modelState = "CANDIDATE";
        g.put(Quantity.of("dead_time", 1.0, "s", "PEM"));
        g.put(Quantity.of("time_constant", 3.0, "s", "PEM"));
        PairModelNote n = PairModelNote.of(g, "66d8", "SLAVE", "LTA_TIC10101");
        assertEquals("VP_TO_PV", n.pathId);
    }
}
