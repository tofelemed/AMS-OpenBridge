package com.ams.flink.cplm;

import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.fusion.EligibilityStatus;
import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.structure.SupportScope;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.junit.Test;

import java.util.Arrays;
import java.util.Map;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * SME review R02 workstream E: CHG-415 (L5, R02 13 / 18, T28 / T29 as "not supported": the voted / compensated PV calculation
 * is deferred), CHG-416 (absent is not zero: counts and values missing from the fused records), CHG-417 (cascade link settings
 * reach the engine).
 */
public class R02WorkstreamETest {
    private static final ObjectMapper M = new ObjectMapper();

    private static CplmLoopStructure parse(String json) {
        return CplmLoopStructureParser.parse("PIC1", json, null);
    }

    private static FusionStep.Outcome step(CplmLongDiagnosticsResult l) {
        return FusionStep.apply(l, null, OpenConditions.none(), HealthLanes.none(),
                CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC));
    }

    private static JsonNode json(CplmGateResult r) throws Exception {
        return M.readTree(r.toJson());
    }

    // ---------------------------------------------------------------- CHG-415 declarations
    @Test
    public void theLoopClassIsReadFromTheStructureValue_aStandaloneDeclarationIsAStructure() {
        CplmLoopStructure s = parse("{\"version\":1,\"normalMode\":null,\"measurementKind\":\"voted_2oo3\",\"memberships\":[]}");
        assertNotNull("a declared standalone loop has a structure", s);
        assertEquals("VOTED_2OO3", s.measurementKind);
        assertNull(s.operationClass);
        assertArrayEquals(new String[]{"MEASUREMENT_KIND_NOT_SUPPORTED:VOTED_2OO3"}, SupportScope.reasons(s));

        assertNull("DIRECT / CONTINUOUS are the defaults, not a declaration",
                parse("{\"version\":1,\"measurementKind\":\"DIRECT\",\"operationClass\":\"CONTINUOUS\",\"memberships\":[]}"));
        assertNull("an unknown word is left out", parse("{\"version\":1,\"measurementKind\":\"TRIPLE\",\"memberships\":[]}"));
        CplmLoopStructure b = parse("{\"version\":1,\"operationClass\":\"BATCH_RECIPE\",\"measurementKind\":\"COMPENSATED\",\"memberships\":[]}");
        assertArrayEquals(new String[]{"MEASUREMENT_KIND_NOT_SUPPORTED:COMPENSATED", "LOOP_CLASS_NOT_SUPPORTED:BATCH_RECIPE"},
                SupportScope.reasons(b));
        assertNull("no declaration, no reason", SupportScope.reasons(parse("{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[]}")));
    }

    @Test
    public void t06_cascadeSettingsCarryTheLinkTransformsAndTheLevels() {
        String m = "{\"version\":1,\"memberships\":[{\"structureId\":\"s1\",\"kind\":\"CASCADE\",\"role\":\"SLAVE\",\"partners\":"
                + "[{\"loopId\":\"TIC2\",\"role\":\"MASTER\"}],\"settings\":{\"linkBias\":-2.5,\"linkRateLimit\":0.4,\"cascadeLevels\":%s}}]}";
        CplmLoopStructure s = parse(String.format(m, "3"));
        CplmLoopStructure.Membership c = s.memberships[0];
        assertEquals(-2.5, c.linkBias, 0);
        assertEquals(0.4, c.linkRateLimit, 0);
        assertEquals(Integer.valueOf(3), c.cascadeLevels);
        assertArrayEquals(new String[]{"LOOP_CLASS_NOT_SUPPORTED:MULTI_STAGE_CASCADE"}, SupportScope.reasons(s));
        assertNull("an ordinary pair", SupportScope.reasons(parse(String.format(m, "2"))));
        assertNull("not a whole number = not declared", parse(String.format(m, "2.5")).memberships[0].cascadeLevels);
        assertNull("out of range = not declared", parse(String.format(m, "9")).memberships[0].cascadeLevels);
    }

    // ---------------------------------------------------------------- CHG-415 through the Fusion job's step
    @Test
    public void t28_t29_aVotedOrCompensatedPvGetsNotSupportedChecksAndNoVerdict() throws Exception {
        CplmLongDiagnosticsResult l = CascadeFusionTest.stiction();
        FusionStep.Outcome judged = step(l);
        assertTrue("the fixture is a finding when judged", judged.result().diagnosis.matches("^(DETECTED|CLASSIFIED|SUSPECTED|CONFIRMED)_.*"));

        CplmLongDiagnosticsResult voted = CascadeFusionTest.stiction();
        voted.notSupported = new String[]{"MEASUREMENT_KIND_NOT_SUPPORTED:VOTED_2OO3"};
        FusionStep.Outcome o = step(voted);
        CplmGateResult r = o.result();
        assertEquals(SupportScope.DIAGNOSIS, r.diagnosis);
        assertEquals("NONE", r.selectedFamily);
        assertTrue("no history vote", o.nextFamilies().stream().allMatch(e -> e.startsWith("NONE")));

        Map<String, String[]> e = EligibilityStatus.of(r);
        for (String g : new String[]{"G3", "G4", "G5", "G6", "G7", "G8", "G9", "G11", "G12", "G13", "G15"}) {
            assertEquals(g, EligibilityStatus.NOT_SUPPORTED, e.get(g)[0]);
            assertEquals(g, "MEASUREMENT_KIND_NOT_SUPPORTED:VOTED_2OO3", e.get(g)[1]);
        }
        for (String g : new String[]{"G0", "G1", "G2"}) assertNull(g + " reads no PV: still evaluated", e.get(g));

        JsonNode j = json(r);
        assertEquals("NOT_SUPPORTED", j.path("eligibility").path("G3").path("status").asText());
        assertEquals("NOT_EVALUATED", j.path("gates").path("G3").asText());
        for (String k : new String[]{"mae", "rmse", "good_error_pct", "pv_std", "effort_ratio", "acf_regularity",
                "triangularity", "valid_turning_angles", "stiction_score", "family_score"}) {
            assertTrue(k + " absent, never 0", j.path(k).isNull());
        }
        assertFalse("the mode share does not read the PV", j.path("auto_pct").isNull());
        assertEquals(0, j.path("hypotheses").size());
    }

    @Test
    public void aBatchRecipeKeepsItsShapeChecks_anExcludedWindowKeepsItsOwnReason() {
        CplmGateResult r = new CplmGateResult();
        r.diagnosis = "CONFIRMED_OSCILLATION";
        r.gate1Status = "PASS"; r.gate2Status = "PASS"; r.gate5Status = "FAIL"; r.gate15Status = "CONFIRMED";
        SupportScope.apply(r, new String[]{"LOOP_CLASS_NOT_SUPPORTED:BATCH_RECIPE"});
        assertEquals(SupportScope.DIAGNOSIS, r.diagnosis);
        Map<String, String[]> e = EligibilityStatus.of(r);
        assertEquals("LOOP_CLASS_NOT_SUPPORTED:BATCH_RECIPE", e.get("G2")[1]);
        assertEquals("FAIL", r.gate5Status);

        CplmGateResult manual = new CplmGateResult();
        manual.diagnosis = "EXCLUDED_MODE";
        SupportScope.apply(manual, new String[]{"MEASUREMENT_KIND_NOT_SUPPORTED:MEDIAN_SELECTED"});
        assertEquals("EXCLUDED_MODE", manual.diagnosis);
        assertEquals(EligibilityStatus.NOT_SUPPORTED, EligibilityStatus.of(manual).get("G5")[0]);
    }

    @Test
    public void aLoopWithoutADeclarationIsByteIdentical() {
        CplmGateResult a = step(CascadeFusionTest.stiction()).result();
        String before = a.toJson();
        SupportScope.apply(a, null);
        assertEquals(before, a.toJson());
        assertNull(a.notSupported);
    }

    @Test
    public void theReasonsTravelOnTheLongTopic() {
        CplmLongDiagnosticsResult l = CascadeFusionTest.stiction();
        assertFalse(l.toJson().contains("not_supported"));
        l.notSupported = new String[]{"LOOP_CLASS_NOT_SUPPORTED:MULTI_STAGE_CASCADE"};
        CplmLongDiagnosticsResult back = CplmLongDiagnosticsResult.fromJson(l.toJson());
        assertArrayEquals(l.notSupported, back.notSupported);
    }

    // ---------------------------------------------------------------- CHG-416 absent is not zero
    @Test
    public void countsOfAGateThatDidNotRunAreAbsent() throws Exception {
        CplmGateResult r = new CplmGateResult();
        r.longMetricsQualified = true;
        r.validTurningAngles = 0; r.acfZeroCrossingCount = 0; r.freezeRunSamples = 0; r.satLimitDwellSamples = 0;
        JsonNode j = json(r);
        for (String k : new String[]{"valid_turning_angles", "acf_zero_crossing_count", "acf_period_candidate_count", "fft_peak_bin",
                "cycle_samples", "completed_cycles", "corner_score_raw", "freeze_run_samples", "pv_quantization_count", "spike_count",
                "sat_limit_dwell_samples", "sat_limit_dwell_s"}) {
            assertTrue(k + " not counted = absent", j.path(k).isNull());
        }
        r.gate5Status = "PASS"; r.gate9Status = "PASS"; r.gate10Status = "PASS"; r.gate11Status = "PASS";
        r.validTurningAngles = 12; r.freezeRunSamples = 0;
        JsonNode k = json(r);
        assertEquals(12, k.path("valid_turning_angles").asInt());
        assertEquals("a counted 0 is a real 0", 0, k.path("freeze_run_samples").asInt());
        assertTrue(k.path("freeze_run_samples").isNumber());
        assertTrue(k.path("acf_zero_crossing_count").isNumber());
    }

    @Test
    public void aValueMissingFromTheLongRecordIsPublishedAbsent() throws Exception {
        CplmLongDiagnosticsResult l = CascadeFusionTest.stiction();
        ObjectNode n = (ObjectNode) M.readTree(l.toJson());
        n.remove("acf_regularity");
        n.putNull("spike_count");
        ((ObjectNode) n.get("short_features")).remove("mae");
        CplmLongDiagnosticsResult back = CplmLongDiagnosticsResult.fromJson(n.toString());
        assertEquals(Arrays.asList("acf_regularity", "spike_count"), back.absentMetrics);
        assertEquals(Arrays.asList("mae"), back.alignedShort.absentMetrics);
        assertNull("a complete record has none", CplmLongDiagnosticsResult.fromJson(l.toJson()).absentMetrics);

        JsonNode j = json(step(back).result());
        assertTrue(j.path("acf_regularity").isNull());
        assertTrue(j.path("spike_count").isNull());
        assertTrue(j.path("mae").isNull());
        assertFalse(json(step(CplmLongDiagnosticsResult.fromJson(l.toJson())).result()).path("mae").isNull());
    }
}
