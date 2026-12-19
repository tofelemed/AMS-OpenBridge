package com.ams.flink.cplm;

import com.ams.flink.cplm.evidence.EvidenceArtifact;
import com.ams.flink.cplm.evidence.FusionArtifacts;
import com.ams.flink.cplm.replay.EvidenceReconstruction;
import com.ams.flink.cplm.response.ResponseCapture;
import com.ams.flink.cplm.response.ResponseEvaluator;
import com.ams.flink.cplm.response.ResponseJobConfig;
import com.ams.flink.cplm.response.event.ResponseEvent;
import com.ams.flink.cplm.structure.StructureTimeline;
import com.ams.flink.cplm.structure.SupportScope;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.junit.Test;

import java.util.ArrayList;
import java.util.List;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-399 (follow-ups of R02 workstreams E and D): (1) the System Response job captures nothing on a loop whose G12 is declared
 * not supported; (2) a reconstructed fused window, an on-demand evaluation and a historical replay of a declared standalone loop
 * are marked as the live one; (3) the recalculation timeline carries the required duty and keeps the loop class.
 */
public class R02SupportFollowUpsTest {
    private static final ObjectMapper M = new ObjectMapper();
    private static final String VOTED = "{\"version\":1,\"normalMode\":null,\"measurementKind\":\"VOTED_2OO3\",\"memberships\":[]}";
    private static final String VOTED_REASON = "MEASUREMENT_KIND_NOT_SUPPORTED:VOTED_2OO3";

    private static CplmLoopStructure parse(String loopId, String json) {
        return CplmLoopStructureParser.parse(loopId, json, null);
    }

    // ---------------------------------------------------------------- (1) System Response capture
    private static ResponseJobConfig cfg() {
        ResponseJobConfig c = new ResponseJobConfig();
        c.preSupportS = 60;
        c.minCaptureS = 120;
        c.maxCaptureS = 900;
        c.tailDwellS = 60;
        c.eventDwellS = 15;
        return c;
    }

    /** A setpoint step 50 to 55 at t = 120 in AUT; the loop carries {@code declared} from {@code fromS} on (null = never). */
    private static List<ResponseCapture.Closed> servoStep(ResponseCapture cap, CplmLoopStructure declared, double fromS) {
        List<ResponseCapture.Closed> closed = new ArrayList<>();
        for (double t = 0; t <= 400; t += 1) {
            CplmNormalizedSample x = new CplmNormalizedSample();
            x.loopId = "FIC1";
            x.loopType = "FIC";
            x.eventTsMs = (long) (t * 1000);
            x.sp = t < 120 ? 50 : 55;
            x.pv = t < 125 ? 50 : 50 + 5 * (1 - Math.exp(-(t - 125) / 20));
            x.op = 60;
            x.mode = "AUT";
            x.quality = "GOOD";
            x.loopStructure = declared != null && t >= fromS ? declared : null;
            closed.addAll(cap.onSample(x, false));
        }
        return closed;
    }

    @Test
    public void theG12ReasonIsTheFirstDeclaredReasonThatCoversG12() {
        assertEquals(VOTED_REASON, SupportScope.g12Reason(parse("FIC1", VOTED)));
        assertEquals("LOOP_CLASS_NOT_SUPPORTED:BATCH_RECIPE",
                SupportScope.g12Reason(parse("FIC1", "{\"version\":1,\"operationClass\":\"BATCH_RECIPE\",\"memberships\":[]}")));
        String cascade = "{\"version\":1,\"memberships\":[{\"structureId\":\"s1\",\"kind\":\"CASCADE\",\"role\":\"SLAVE\",\"partners\":"
                + "[{\"loopId\":\"TIC2\",\"role\":\"MASTER\"}],\"settings\":{\"cascadeLevels\":%s}}]}";
        assertEquals("LOOP_CLASS_NOT_SUPPORTED:MULTI_STAGE_CASCADE", SupportScope.g12Reason(parse("FIC1", String.format(cascade, "3"))));
        assertNull("an ordinary cascade pair", SupportScope.g12Reason(parse("FIC1", String.format(cascade, "2"))));
        assertNull("a normal mode only", SupportScope.g12Reason(parse("FIC1", "{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[]}")));
        assertNull(SupportScope.g12Reason(null));
    }

    @Test
    public void anUndeclaredLoopStillCapturesItsStep() {
        ResponseCapture cap = new ResponseCapture("FIC1", cfg());
        servoStep(cap, null, 0);
        assertFalse(cap.machine().events().isEmpty());
        assertFalse(String.valueOf(cap.machine().events().get(0).censorReason).startsWith(SupportScope.RESPONSE_CENSOR));
    }

    @Test
    public void aDeclaredLoopOpensNoEvent() {
        ResponseCapture cap = new ResponseCapture("FIC1", cfg());
        assertTrue(servoStep(cap, parse("FIC1", VOTED), 0).isEmpty());
        assertTrue("no event, no model, no tuning advice", cap.machine().events().isEmpty());
    }

    @Test
    public void aDeclarationArrivingDuringAnEventCensorsItAndItTeachesNothing() {
        ResponseCapture cap = new ResponseCapture("FIC1", cfg());
        List<ResponseCapture.Closed> closed = servoStep(cap, parse("FIC1", VOTED), 200);
        assertEquals(1, cap.machine().events().size());
        ResponseEvent e = cap.machine().events().get(0);
        assertEquals("CENSORED", e.captureState);
        assertEquals("LOOP_NOT_SUPPORTED:" + VOTED_REASON, e.censorReason);
        assertEquals(200_000.0, e.tEndMs, 0);
        assertEquals(1, closed.size());
        assertTrue(ResponseEvaluator.censored(closed.get(0)));
        assertNull("a censored event never becomes the validation holdout", ResponseEvaluator.holdoutCandidate(closed.get(0)));
    }

    // ---------------------------------------------------------------- (2) bounded paths
    private static final long FROM = SynTic001ReferenceGenerator.windowStartMs();
    private static final long TO = SynTic001ReferenceGenerator.windowEndMs();

    /** The registry's envelope for SYN_TIC_001 declaring a voted PV (the compacted metadata topic's value). */
    private static final CplmDynamicsParameterSetSupport.Lookup DECLARED =
            key -> ("SYN_TIC_001:" + CplmLoopStructure.ATTR).equals(key) ? VOTED : null;

    private static String expectedDiagnosis(String undeclared) {
        return undeclared.startsWith("EXCLUDED_") || "INSUFFICIENT_DATA".equals(undeclared) ? undeclared : SupportScope.DIAGNOSIS;
    }

    @Test
    public void aReconstructedFusedWindowIsMarkedAsTheLiveOne() {
        List<CplmNormalizedSample> samples = SynTic001ReferenceGenerator.generate();
        CplmGateResult live = CplmGateFusionEngine.fuse(CplmGateEngine.computeShortFeatures(samples, FROM, TO, "24h"),
                CplmGateEngine.computeLongDiagnostics(samples, FROM, TO, "24h"));
        String undeclared = live.diagnosis;
        SupportScope.apply(live, new String[]{VOTED_REASON});                 // what the Fusion job publishes (FusionStep)
        assertEquals(expectedDiagnosis(undeclared), live.diagnosis);
        EvidenceArtifact liveG15 = only(FusionArtifacts.artifacts(live), "G15");

        String g15 = live.methodRunIds.get("G15");
        EvidenceReconstruction.Target t = new EvidenceReconstruction.Target(g15, "G15", "24h", FROM, TO);
        EvidenceArtifact rebuilt = only(EvidenceReconstruction.rebuild(samples, t, null, new String[]{VOTED_REASON}), "G15");
        assertEquals(g15, rebuilt.methodRunId);
        assertEquals(liveG15.provenance.get("case_state"), rebuilt.provenance.get("case_state"));
        assertEquals(expectedDiagnosis(undeclared), rebuilt.provenance.get("case_state"));

        EvidenceArtifact plain = only(EvidenceReconstruction.rebuild(samples, t, null), "G15");
        assertEquals("no reasons: exactly as before", undeclared, plain.provenance.get("case_state"));
    }

    @Test
    public void aStandaloneDeclaredLoopIsMarkedInAReplayOrOnDemandWindow() throws Exception {
        CplmGateResult undeclared = CplmHistoricalReplayJob.computeWindow(SynTic001ReferenceGenerator.generate(), FROM, TO, false, false,
                CplmDynamicsParameterSetSupport.NONE, null);
        assertNull(undeclared.notSupported);
        CplmGateResult declared = CplmHistoricalReplayJob.computeWindow(SynTic001ReferenceGenerator.generate(), FROM, TO, false, false,
                DECLARED, null);
        assertNotNull("read from the registry: the samples carry no structure here", declared.notSupported);
        assertEquals(VOTED_REASON, declared.notSupported.get("G12"));
        assertEquals("NOT_EVALUATED", declared.gate12Status);
        assertEquals(expectedDiagnosis(undeclared.diagnosis), declared.diagnosis);
        assertEquals("NOT_SUPPORTED", M.readTree(declared.toJson()).path("eligibility").path("G4").path("status").asText());
    }

    private static EvidenceArtifact only(List<EvidenceArtifact> artifacts, String gate) {
        EvidenceArtifact found = null;
        for (EvidenceArtifact a : artifacts) {
            if (!gate.equals(a.gate) || a.provenance.get("case_state") == null) continue;
            assertNull("one " + gate + " decision record", found);
            found = a;
        }
        assertNotNull(gate + " decision record", found);
        return found;
    }

    // ---------------------------------------------------------------- (3) recalculation timeline
    @Test
    public void aSegmentCarriesTheRequiredDutyToTheRecalculation() throws Exception {
        String seg = "{\"version\":1,\"normalMode\":\"CAS\",\"requiredDuty\":{\"kind\":\"EXCEPT_MODES\",\"exceptModes\":[\"AUT\"]},"
                + "\"memberships\":[{\"structureId\":\"s1\",\"kind\":\"CASCADE\",\"role\":\"SLAVE\",\"outputDrives\":\"VALVE\","
                + "\"validFrom\":\"2026-12-01T00:00:00Z\",\"partners\":[{\"loopId\":\"TIC1\",\"role\":\"MASTER\"}]}]}";
        String list = "[{\"loop_id\":\"FIC1\",\"from_ms\":0,\"to_ms\":null,\"structure\":" + M.writeValueAsString(seg) + "}]";
        StructureTimeline tl = StructureTimeline.parse(M.readTree(list));
        CplmLoopStructure s = tl.at("FIC1", 1_000L, CplmDynamicsParameterSetSupport.NONE);
        assertEquals("EXCEPT_MODES", s.requiredDuty);
        assertArrayEquals(new String[]{"AUT"}, s.dutyExceptModes);
        // the live envelope's value parses to the same duty: a recalculated window judges as the live one
        CplmLoopStructure live = parse("FIC1", seg);
        assertEquals(live.requiredDuty, s.requiredDuty);
        assertArrayEquals(live.dutyExceptModes, s.dutyExceptModes);
    }

    @Test
    public void aMembershipNotYetValidKeepsTheLoopClassAndTheDuty() throws Exception {
        long validFrom = java.time.Instant.parse("2026-12-18T00:00:00Z").toEpochMilli();
        String now = "{\"version\":1,\"measurementKind\":\"VOTED_2OO3\",\"requiredDuty\":{\"kind\":\"ALWAYS\"},\"memberships\":["
                + "{\"structureId\":\"s1\",\"kind\":\"CASCADE\",\"role\":\"SLAVE\",\"validFrom\":\"2026-12-18T00:00:00Z\","
                + "\"partners\":[{\"loopId\":\"TIC1\",\"role\":\"MASTER\"}]}]}";
        CplmDynamicsParameterSetSupport.Lookup lookup = key -> ("FIC1:" + CplmLoopStructure.ATTR).equals(key) ? now : null;
        CplmLoopStructure before = StructureTimeline.parse(M.createArrayNode()).at("FIC1", validFrom - 1, lookup);
        assertNotNull(before);
        assertEquals("the structure did not exist yet", 0, before.memberships.length);
        assertEquals("VOTED_2OO3", before.measurementKind);
        assertEquals("ALWAYS", before.requiredDuty);
        assertArrayEquals(new String[]{VOTED_REASON}, SupportScope.reasons(before));
        assertEquals(1, StructureTimeline.parse(M.createArrayNode()).at("FIC1", validFrom, lookup).memberships.length);
    }
}
