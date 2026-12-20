package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.backfill.RecalcPlan;
import com.ams.flink.cplm.response.cascade.CascadeResponseRules;
import com.ams.flink.cplm.response.controller.ControllerSnapshot;
import com.ams.flink.cplm.response.estimation.EstimatorRegistry;
import com.ams.flink.cplm.response.estimation.OutputErrorEstimator;
import com.ams.flink.cplm.response.event.EventType;
import com.ams.flink.cplm.response.event.InputPathResolver;
import com.ams.flink.cplm.response.event.ResponseEvent;
import com.ams.flink.cplm.response.model.ModelFamily;
import org.apache.flink.api.java.utils.ParameterTool;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.junit.Test;

import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Base64;
import java.util.Collections;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-443 (lab follow-up 20 Dec 2026): a standalone loop in automatic opened INPUT_TEST events on its own OP moves - its
 * controller's feedback - and fitted them with the open-loop output-error method. An input test is only an open-loop
 * experiment; every capture mode is closed loop (manual words never capture, an unknown mode captures nothing), so no loop
 * opens one and one the capture made is not legal. The set-point events keep the closed-loop method. The job argument
 * {@code --response-closed-loop-input-tests true} restores the previous behaviour exactly (the rollback switch).
 */
public class StandaloneInputTestRuleTest {
    private static final ObjectMapper M = new ObjectMapper();

    private static ResponseJobConfig cfg(boolean rollback) {
        ResponseJobConfig c = new ResponseJobConfig();
        c.preSupportS = 60;
        c.minCaptureS = 120;
        c.maxCaptureS = 900;
        c.tailDwellS = 60;
        c.stableBandEu = 0.6;
        c.stepMinInputEu = 1.0;
        c.eventDwellS = 15;
        c.delayGridS = 5;
        c.thetaMaxS = 30;
        c.tauMaxS = 300;
        c.fitBudgetMs = 60_000;
        c.closedLoopInputTests = rollback;
        return c;
    }

    private static CplmNormalizedSample sample(double tS, double pv, double sp, double op, String mode) {
        CplmNormalizedSample x = new CplmNormalizedSample();
        x.loopId = "FIC1";
        x.loopType = "FIC";
        x.eventTsMs = (long) (tS * 1000);
        x.pv = pv;
        x.sp = sp;
        x.op = op;
        x.mode = mode;
        x.quality = "GOOD";
        return x;
    }

    /** The controller moves the OP 40 -> 45 at 300 s (feedback: SP unchanged), the PV answers (K 3, tau 20 s); no SP step. */
    private static List<ResponseCapture.Closed> outputMove(ResponseCapture cap, String mode) {
        List<ResponseCapture.Closed> closed = new ArrayList<>();
        for (double t = 0; t <= 900; t += 1) {
            double op = t < 300 ? 40 : 45;
            double pv = t < 304 ? 100 : 100 + 15 * (1 - Math.exp(-(t - 304) / 20.0));
            closed.addAll(cap.onSample(sample(t, pv, 100, op, mode), false));
        }
        return closed;
    }

    @Test
    public void aLoopInAutomaticOpensNoInputTestOnItsOwnOutputMove() {
        ResponseCapture cap = new ResponseCapture("FIC1", cfg(false));
        assertTrue("no event: the OP move is feedback", outputMove(cap, "AUT").isEmpty());
        assertTrue(cap.machine().events().isEmpty());

        // the rollback switch: the previous behaviour, an INPUT_TEST at the move
        ResponseCapture old = new ResponseCapture("FIC1", cfg(true));
        outputMove(old, "AUT");
        assertEquals(EventType.INPUT_TEST, old.machine().events().get(0).type);
        assertEquals(300_000.0, old.machine().events().get(0).t0Ms, 0);
    }

    @Test
    public void manualAndUnknownModesCaptureNothing() {
        // owner decision 22 Nov item 1 (no capture in manual) is kept; an unknown mode is not open loop: no input test either
        for (String mode : new String[] {"MAN", "UNKNOWN", null, "IMAN", "ROUT"}) {
            ResponseCapture cap = new ResponseCapture("FIC1", cfg(false));
            outputMove(cap, mode);
            assertTrue("mode " + mode, cap.machine().events().isEmpty());
        }
    }

    @Test
    public void theSetPointStepIsStillTheEventAndASlaveOpensNoInputTest() {
        // CascadeMasterOuterModelTest's shape: OP 40 -> 43 at 370 s (feedback), SP 50 -> 55 at 400 s with its kick
        ResponseCapture cap = new ResponseCapture("FIC1", cfg(false));
        for (double t = 0; t <= 1200; t += 5) {
            double sp = t < 400 ? 50 : 55, op = t < 370 ? 40 : t < 400 ? 43 : 48;
            double pv = t < 400 ? 50 : 55 - 5 * Math.exp(-(t - 400) / 20.0);
            cap.onSample(sample(t, pv, sp, op, "AUT"), false);
        }
        ResponseEvent first = cap.machine().events().get(0);
        assertEquals(EventType.SERVO_STEP, first.type);
        assertEquals(400_000.0, first.t0Ms, 0);

        // a cascade slave in CAS (no CHG-440 role flag): its OP move opens nothing either
        ResponseJobConfig c = cfg(false);
        ResponseCapture slave = new ResponseCapture("FIC1", c);
        for (double t = 0; t <= 900; t += 1) {
            double op = t < 300 ? 40 : 45;
            double pv = t < 304 ? 100 : 100 + 15 * (1 - Math.exp(-(t - 304) / 20.0));
            slave.onSample(sample(t, pv, 100, op, "CAS"), false, CascadeResponseRules.input(CascadeMasterOuterModelTest.SLAVE, "CAS", "AUT", c));
        }
        assertTrue(slave.machine().events().isEmpty());
    }

    @Test
    public void anInputTestOnFeedbackIsNotLegal() {
        InputPathResolver.Path op = InputPathResolver.Path.OP_TO_PV, vp = InputPathResolver.Path.VP_TO_PV;
        assertEquals(EstimatorRegistry.OP_IS_FEEDBACK, EstimatorRegistry.legality(op, EventType.INPUT_TEST, ModelFamily.FOPDT, true, true));
        assertEquals(EstimatorRegistry.OP_IS_FEEDBACK, EstimatorRegistry.legality(vp, EventType.INPUT_TEST, ModelFamily.IPDT, true, true));
        assertNull(EstimatorRegistry.forPath(op, EventType.INPUT_TEST, ModelFamily.FOPDT, true, true));
        assertEquals("not feedback: as before", "OK", EstimatorRegistry.legality(op, EventType.INPUT_TEST, ModelFamily.FOPDT, true, false));
        assertTrue(EstimatorRegistry.forPath(op, EventType.INPUT_TEST, ModelFamily.FOPDT, true, false) instanceof OutputErrorEstimator);
        assertEquals("set-point steps keep the closed-loop method", "PEM_REQUIRED_FOR_CLOSED_LOOP",
                EstimatorRegistry.legality(op, EventType.SERVO_STEP, ModelFamily.FOPDT, true, true));
        assertEquals("an approved exogenous test record", "OK",
                EstimatorRegistry.legality(InputPathResolver.Path.EXOGENOUS_TEST, EventType.INPUT_TEST, ModelFamily.FOPDT, true, true));
        assertEquals("a closed master keeps its own reason", EstimatorRegistry.MASTER_OP_IS_FEEDBACK,
                EstimatorRegistry.legality(InputPathResolver.Path.SLAVE_SP_TO_PV, EventType.INPUT_TEST, ModelFamily.FOPDT, true, true));
        assertEquals("UNSUPPORTED_MODEL_FAMILY", EstimatorRegistry.legality(op, EventType.INPUT_TEST, ModelFamily.UNSUPPORTED_INVERSE, true, true));
    }

    @Test
    public void anInputTestTheCaptureMadeIsNotFittedWithoutTheSwitch() {
        ResponseCapture old = new ResponseCapture("FIC1", cfg(true));
        List<ResponseCapture.Closed> closed = outputMove(old, "AUT");
        assertEquals(1, closed.size());
        assertTrue("captured in a closed-loop mode", closed.get(0).closedLoop);
        G12Result now = new ResponseEvaluator(cfg(false)).evaluate(closed.get(0), ModelFamily.FOPDT, null, 0, ControllerSnapshot.unknown(),
                1_797_000_000_000L, "LIVE", "", 0).result;
        assertEquals(EstimatorRegistry.OP_IS_FEEDBACK, now.subgates.get("D").outputs.get("legality"));
        assertEquals("UNSUPPORTED", now.subgates.get("D").state);
        assertEquals("NONE", now.modelState);
        G12Result before = new ResponseEvaluator(cfg(true)).evaluate(closed.get(0), ModelFamily.FOPDT, null, 0, ControllerSnapshot.unknown(),
                1_797_000_000_000L, "LIVE", "", 0).result;
        assertEquals("OK", before.subgates.get("D").outputs.get("legality"));
        assertEquals("CANDIDATE", before.modelState);
    }

    @Test
    public void theSwitchIsAJobArgumentOutsideTheHashAndReachesTheRecalculation() {
        ResponseJobConfig d = ResponseJobConfig.fromArgs(new String[0]);
        assertTrue("default: owner 20 Dec kept the 22 Nov rule", d.closedLoopInputTests);
        ResponseJobConfig off = ResponseJobConfig.fromArgs(new String[] {"--response-closed-loop-input-tests", "false"});
        assertFalse(off.closedLoopInputTests);
        assertFalse(off.copy().closedLoopInputTests);
        assertFalse(off.underBundle("b1", Collections.emptyMap()).closedLoopInputTests);
        assertEquals("the switch is outside the hash", d.bundleHash(), off.bundleHash());

        String loops = "[{\"loop_id\":\"FIC1\",\"site\":\"hdpe\",\"loop_type\":\"FIC\",\"iotdb_device\":\"root.hdpe.cpm.FIC1\"}]";
        long firstMark = LoopSim.T0_MS + 15 * 60_000L, day = 24 * 3_600_000L;
        String args = "--analysis-run-id run-x --loops-b64 " + Base64.getEncoder().encodeToString(loops.getBytes(StandardCharsets.UTF_8))
                + " --read-from-ms " + (firstMark - day) + " --first-mark-ms " + firstMark + " --last-mark-ms " + (firstMark + 3_600_000L);
        assertTrue(RecalcPlan.fromArgs(ParameterTool.fromArgs(args.split(" ")), Collections.emptyMap()).responseConfig.closedLoopInputTests);
        String withSwitch = args + " --response-closed-loop-input-tests false";
        assertFalse(RecalcPlan.fromArgs(ParameterTool.fromArgs(withSwitch.split(" ")), Collections.emptyMap()).responseConfig.closedLoopInputTests);
    }

    /**
     * The frozen standalone scenario (LoopTypesPhase3ParityTest) is byte-identical under both rules: its only output step is
     * made in MAN (95-100 min), where nothing is captured, and every event it has is a set-point step in AUT. Prints both
     * runs' events so a future difference can be explained event by event.
     */
    @Test
    public void theFrozenStandaloneScenarioIsTheSameUnderBothRules() throws Exception {
        String[] rollback = {"--g12-fit-budget-ms", "600000", "--response-closed-loop-input-tests", "true"};
        List<CplmNormalizedSample> samples = LoopSim.standalone("FIC20401", 4 * 3600);
        LoopTypesPhase3ParityTest.Live before = LoopTypesPhase3ParityTest.live(samples, rollback);
        LoopTypesPhase3ParityTest.Live now = LoopTypesPhase3ParityTest.live(LoopSim.standalone("FIC20401", 4 * 3600),
                new String[] {"--g12-fit-budget-ms", "600000", "--response-closed-loop-input-tests", "false"});
        System.out.println("CHG443_ROLLBACK " + summary(before.results));
        System.out.println("CHG443_DEFAULT  " + summary(now.results));
        assertEquals(LoopTypesPhase3ParityTest.LIVE_RESULTS_SHA256, LoopTypesPhase3ParityTest.digest(before.results));
        assertEquals(LoopTypesPhase3ParityTest.LIVE_EVIDENCE_SHA256, LoopTypesPhase3ParityTest.digest(before.evidence));
        assertEquals(LoopTypesPhase3ParityTest.REPLAY_RESULTS_SHA256,
                LoopTypesPhase3ParityTest.digest(LoopTypesPhase3ParityTest.replay(LoopSim.standalone("FIC20401", 4 * 3600), rollback)));
        for (String j : now.results) assertFalse("no input test under the strict rule", j.contains("\"INPUT_TEST\""));
        assertEquals(LoopTypesPhase3ParityTest.LIVE_RESULTS_SHA256, LoopTypesPhase3ParityTest.digest(now.results));
    }

    /** Each result as "start(s from T0):type:state[:censor]:model:validation". */
    private static String summary(List<String> results) throws Exception {
        StringBuilder sb = new StringBuilder();
        for (String j : results) {
            JsonNode n = M.readTree(j);
            JsonNode b = n.path("subgates").path("B").path("outputs");
            sb.append((n.path("window_start_ms").asLong() - LoopSim.T0_MS) / 1000).append(':').append(b.path("event_type").asText())
                    .append(':').append(b.path("capture_state").asText());
            if (!b.path("censor_reason").asText().isEmpty()) sb.append(':').append(b.path("censor_reason").asText());
            sb.append(':').append(n.path("model_state").asText()).append(':')
                    .append(n.path("subgates").path("E").path("outputs").path("verdict").asText("-")).append(' ');
        }
        return sb.toString().trim();
    }
}
