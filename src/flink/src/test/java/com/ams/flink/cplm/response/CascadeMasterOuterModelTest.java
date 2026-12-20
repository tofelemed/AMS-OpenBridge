package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.cascade.CascadeResponseRules;
import com.ams.flink.cplm.response.cascade.CascadeRole;
import com.ams.flink.cplm.response.cascade.RoleInput;
import com.ams.flink.cplm.response.controller.ControllerSnapshot;
import com.ams.flink.cplm.response.estimation.EstimationResult;
import com.ams.flink.cplm.response.estimation.EstimatorRegistry;
import com.ams.flink.cplm.response.estimation.EstimatorSettings;
import com.ams.flink.cplm.response.estimation.OutputErrorEstimator;
import com.ams.flink.cplm.response.event.EventType;
import com.ams.flink.cplm.response.event.InputPathResolver;
import com.ams.flink.cplm.response.event.ResponseEvent;
import com.ams.flink.cplm.response.metrics.EventDataset;
import com.ams.flink.cplm.response.model.ModelFamily;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-440 (lab 20 Dec 2026, scenario cascade-sp-steps): the cascade pair's outer model read tau 7199.99 s - the 7200 s bound.
 * The master's events were INPUT_TEST: feedback moves of its OP while closed (it is in automatic then), fitted with the
 * open-loop output-error method, and each one, while open, hid the master's set-point steps. Now a closed master opens
 * set-point events only (the closed-loop method), its input tests are not legal, and any fit pinned at a bound publishes no
 * model ("model not identified").
 */
public class CascadeMasterOuterModelTest {
    static final String MASTER_JSON = "{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"MASTER\",\"outputDrives\":\"SLAVE_SP\",\"partners\":[{\"loopId\":\"FIC1\",\"role\":\"SLAVE\"}]}]}";
    static final String SLAVE_JSON = "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"SLAVE\",\"outputDrives\":\"VALVE\",\"partners\":[{\"loopId\":\"TIC1\",\"role\":\"MASTER\"}]}]}";
    static final CascadeRole MASTER = CascadeRole.of(CplmLoopStructureParser.parse("TIC1", MASTER_JSON, null));
    static final CascadeRole SLAVE = CascadeRole.of(CplmLoopStructureParser.parse("FIC1", SLAVE_JSON, null));

    private static ResponseJobConfig cfg() {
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
        return c;
    }

    private static CplmNormalizedSample sample(double tS, double pv, double sp, double op) {
        CplmNormalizedSample x = new CplmNormalizedSample();
        x.loopId = "TIC1";
        x.loopType = "TIC";
        x.eventTsMs = (long) (tS * 1000);
        x.pv = pv;
        x.sp = sp;
        x.op = op;
        x.mode = "AUT";
        x.quality = "GOOD";
        return x;
    }

    /**
     * The lab shape: the controller moves the OP 40 -> 43 at 370 s (feedback), the set point steps 50 -> 55 at 400 s with its
     * proportional kick (OP 48), the PV follows the set point. Returns the events the capture opened.
     */
    private static List<ResponseEvent> capture(RoleInput role, List<ResponseCapture.Closed> closed) {
        return capture(role, closed, cfg());
    }

    private static List<ResponseEvent> capture(RoleInput role, List<ResponseCapture.Closed> closed, ResponseJobConfig c) {
        ResponseCapture cap = new ResponseCapture("TIC1", c);
        cap.setCommandPath("OP_TO_VALVE");
        for (double t = 0; t <= 1200; t += 5) {
            double sp = t < 400 ? 50 : 55, op = t < 370 ? 40 : t < 400 ? 43 : 48;
            double pv = t < 400 ? 50 : 55 - 5 * Math.exp(-(t - 400) / 20.0);
            closed.addAll(cap.onSample(sample(t, pv, sp, op), false, role));
        }
        return new ArrayList<>(cap.machine().events());
    }

    @Test
    public void aClosedMastersOpMovesOpenNoEventAndItsSetPointStepIsAServoStep() {
        ResponseJobConfig cfg = cfg();
        RoleInput master = CascadeResponseRules.input(MASTER, "AUT", "CAS", cfg);
        assertTrue("a closed master opens set-point events only", master.referenceOnly);
        List<ResponseCapture.Closed> closed = new ArrayList<>();
        List<ResponseEvent> events = capture(master, closed);
        assertFalse(events.isEmpty());
        for (ResponseEvent e : events) assertEquals("no input test on a closed master", EventType.SERVO_STEP, e.type);
        assertEquals("the set-point step is the event", 400_000.0, events.get(0).t0Ms, 0);
        assertEquals("SLAVE_SP_TO_PV", events.get(0).pathId);
        assertEquals(1, closed.size());
        assertEquals("COMPLETE", closed.get(0).event.captureState);
        G12Result g = new ResponseEvaluator(cfg).evaluate(closed.get(0), ModelFamily.FOPDT, null, 0, ControllerSnapshot.unknown(),
                1_797_000_000_000L, "LIVE", "", 0).result;
        assertEquals("the closed-loop method", "PEM_REQUIRED_FOR_CLOSED_LOOP", g.subgates.get("D").outputs.get("legality"));

        // CHG-443: by default (owner 20 Dec: the 22 Nov rule) a standalone loop in automatic still opens the input test at
        // 370 s; under the strict rule (--response-closed-loop-input-tests false) the set-point step at 400 s is the event
        List<ResponseEvent> alone = capture(null, new ArrayList<>());
        assertEquals("standalone, default: the output move is the event", EventType.INPUT_TEST, alone.get(0).type);
        assertEquals(370_000.0, alone.get(0).t0Ms, 0);
        ResponseJobConfig strict = cfg();
        strict.closedLoopInputTests = false;
        List<ResponseEvent> aloneStrict = capture(null, new ArrayList<>(), strict);
        assertEquals("standalone, strict rule: the set-point step is the event", EventType.SERVO_STEP, aloneStrict.get(0).type);
        assertEquals(400_000.0, aloneStrict.get(0).t0Ms, 0);
        assertFalse(CascadeResponseRules.input(SLAVE, "CAS", "AUT", cfg).referenceOnly);
    }

    @Test
    public void aClosedMastersInputTestIsNotLegal() {
        InputPathResolver.Path slaveSp = InputPathResolver.Path.SLAVE_SP_TO_PV;
        assertEquals(EstimatorRegistry.MASTER_OP_IS_FEEDBACK, EstimatorRegistry.legality(slaveSp, EventType.INPUT_TEST, ModelFamily.FOPDT, true));
        assertNull(EstimatorRegistry.forPath(slaveSp, EventType.INPUT_TEST, ModelFamily.FOPDT, true));
        assertEquals("PEM_REQUIRED_FOR_CLOSED_LOOP", EstimatorRegistry.legality(slaveSp, EventType.SERVO_STEP, ModelFamily.FOPDT, true));
        assertEquals("an unsupported family still says so", "UNSUPPORTED_MODEL_FAMILY",
                EstimatorRegistry.legality(slaveSp, EventType.INPUT_TEST, ModelFamily.UNSUPPORTED_INVERSE, true));
        assertEquals("the old rule without the applied input", "CASCADE_MASTER_OP_IS_NOT_AN_APPLIED_INPUT",
                EstimatorRegistry.legality(slaveSp, EventType.INPUT_TEST, ModelFamily.FOPDT, false));
        assertTrue("a valve loop's input test keeps the open-loop method",
                EstimatorRegistry.forPath(InputPathResolver.Path.OP_TO_PV, EventType.INPUT_TEST, ModelFamily.FOPDT, true) instanceof OutputErrorEstimator);
    }

    /** An OP step and a PV that only ramps (an integrator) over 300 s after it: an FOPDT fit runs tau to its 300 s bound. */
    private static ResponseCapture.Closed rampEvent() {
        int n = 73;
        double t0 = 60;
        double[] t = new double[n], y = new double[n], r = new double[n], u = new double[n];
        boolean[] v = new boolean[n];
        for (int i = 0; i < n; i++) {
            t[i] = 5.0 * i;
            u[i] = t[i] < t0 ? 40 : 45;
            y[i] = 100 + (t[i] < t0 + 5 ? 0 : 0.02 * (t[i] - t0 - 5));
            r[i] = 100;
            v[i] = true;
        }
        ResponseEvent e = new ResponseEvent(ResponseEvent.idFor("FIC9", (long) (t0 * 1000), EventType.INPUT_TEST, "h"), "FIC9",
                EventType.INPUT_TEST, "OP_TO_PV", t0 * 1000, 40, 45, Collections.singletonList(new double[] {t0 * 1000, 45}));
        e.tEndMs = t[n - 1] * 1000;
        e.captureState = "COMPLETE";
        return new ResponseCapture.Closed(e, new EventDataset(t, y, r, u, v, t0, t[n - 1]), 40, 100, 100, 5.0, "OP_ASSUMED_APPLIED", true);
    }

    @Test
    public void aFitPinnedAtABoundIsNoModel() {
        ResponseJobConfig cfg = cfg();
        ResponseCapture.Closed c = rampEvent();
        EstimatorSettings s = new EstimatorSettings();
        s.tauMaxS = cfg.tauMaxS;
        s.thetaMaxS = cfg.thetaMaxS;
        s.minInputEu = cfg.stepMinInputEu;
        EstimationResult raw = new OutputErrorEstimator().estimate(c.data, c.u0, ModelFamily.FOPDT, s);
        assertTrue("the premise: the fit runs to the bound (tau " + raw.best().model.tau + ")", raw.best().boundsHit);

        G12Result g = new ResponseEvaluator(cfg).evaluate(c, ModelFamily.FOPDT, null, 0, ControllerSnapshot.unknown(),
                1_797_000_000_000L, "LIVE", "", 0).result;
        assertEquals("NONE", g.modelState);
        assertEquals("MODEL_NOT_IDENTIFIED", g.subgates.get("D").state);
        assertEquals("PARAMETER_AT_BOUND", g.subgates.get("D").outputs.get("reason"));
        assertTrue(String.valueOf(g.subgates.get("D").outputs.get("rejected_model")).contains("tau"));
        assertFalse("no time constant published", g.metrics.get("time_constant").available());
        assertFalse(g.metrics.get("process_gain").available());
        assertEquals("OBSERVED_ONLY", g.finding);
        assertEquals("NOT_EVALUATED", g.subgates.get("H").state);
    }
}
