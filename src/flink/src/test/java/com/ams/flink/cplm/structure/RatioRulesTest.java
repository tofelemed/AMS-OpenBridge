package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import org.junit.Test;

import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static com.ams.flink.cplm.structure.Phase5Samples.*;
import static org.junit.Assert.*;

/** CHG-360 (loop types Phase 5, item 5.2): ratio = follow + ratio error, never a ratio error at very low wild flow. */
public class RatioRulesTest {
    private static final int N = 200;
    // R02 D07 (CHG-403): a ratio claim needs the declared basis and bias
    private static final String SETTINGS = "{\"ratio\":0.08,\"ratioBasis\":\"VOLUME\",\"ratioBias\":0}";

    private static CplmLoopStructure ratio(String settings) {
        return structure("R1", "RATIO", "RATIO_SLAVE", partner("W1", "WILD_FLOW"), settings);
    }

    private static TypeAssessment run(CplmLoopStructure st, List<CplmNormalizedSample> slave, List<CplmNormalizedSample> wild) {
        Map<String, List<CplmNormalizedSample>> peers = new HashMap<>();
        if (wild != null) peers.put("W1", wild);
        return TypeEvaluator.evaluate("R1", st, slave, peers, START, end(N), null);
    }

    @Test
    public void aRatioSlaveThatFollowsIsClear() {
        List<CplmNormalizedSample> wild = series(N, i -> sample("W1", i, 20.0, 20.0, 50, "AUT"));
        List<CplmNormalizedSample> slave = series(N, i -> sample("R1", i, 1.6 + (i % 2 == 0 ? 0.002 : -0.002), 1.6, 40, "CAS"));
        TypeAssessment a = run(ratio(SETTINGS), slave, wild);
        assertEquals("RATIO", a.kind);
        assertEquals("PARTNER_LOOP", a.wildFlowSource);
        assertEquals("SETTING", a.ratioSource);
        assertEquals("OK", a.signalState);
        assertEquals("OK", a.ratioErrorState);
        assertEquals("OK", a.ratioLinkState);
        assertEquals("FOLLOWS", a.followState);
        assertEquals(1.0, a.activeShare, 1e-12);
        assertEquals(0.0, a.lowWildFlowShare, 1e-12);
        assertTrue(a.flags.isEmpty());
    }

    @Test
    public void noRatioErrorWhileTheWildFlowIsVeryLow() {
        // first half normal; second half the wild flow is near zero and the slave PV no longer matches the ratio at all
        List<CplmNormalizedSample> wild = series(N, i -> sample("W1", i, i < N / 2 ? 20.0 : 0.3, 0, 50, "AUT"));
        List<CplmNormalizedSample> slave = series(N, i -> i < N / 2
                ? sample("R1", i, 1.6, 1.6, 40, "CAS") : sample("R1", i, 0.05, 0.024, 2, "CAS"));
        TypeAssessment a = run(ratio(SETTINGS), slave, wild);
        assertEquals(1.0, a.lowWildFlowLimit, 1e-9);                   // 5 % of the window's highest wild flow (20)
        assertEquals(0.5, a.lowWildFlowShare, 1e-12);
        assertEquals("OK", a.ratioErrorState);                            // only the samples above the limit are judged
        assertTrue(a.flags.contains("RATIO_LOW_WILD_FLOW"));
        assertFalse(a.flags.contains("RATIO_ERROR_HIGH"));
        // the whole window at very low wild flow: never HIGH, not resolvable
        List<CplmNormalizedSample> lowWild = series(N, i -> sample("W1", i, 0.3, 0, 50, "AUT"));
        List<CplmNormalizedSample> lowSlave = series(N, i -> sample("R1", i, 0.05, 0.024, 2, "CAS"));
        TypeAssessment b = TypeEvaluator.evaluate("R1", ratio("{\"ratio\":0.08,\"ratioLowWildFlow\":1.0,\"ratioBasis\":\"VOLUME\","
                + "\"ratioBias\":0}"), lowSlave, Collections.singletonMap("W1", lowWild), START, end(N), null);
        // R02 9 (T15): not a ratio error and not "OK" - the ratio cannot be evaluated at this wild flow
        assertEquals(RatioRules.LOW_WILD_FLOW, b.ratioErrorState);
        assertEquals("DECLARED", b.lowWildFlowSource);
        assertEquals(0, (int) b.ownMaskedSamples);
    }

    @Test
    public void aWrongRatioIsHighAndTheSignalsWinOverTheSetting() {
        // no wild flow loop: the wild_flow and ratio_sp member signals on the slave are used
        List<CplmNormalizedSample> slave = series(N, i -> with(with(sample("R1", i, 2.0, 1.6, 40, "CAS"),
                MemberSignals.WILD_FLOW, 20.0), MemberSignals.RATIO_SP, 0.08));
        TypeAssessment a = run(structure("R1", "RATIO", "RATIO_SLAVE", null, "{\"ratio\":0.5,\"ratioBasis\":\"VOLUME\",\"ratioBias\":0}"),
                slave, null);
        assertEquals("SIGNAL", a.wildFlowSource);
        assertEquals("SIGNAL", a.ratioSource);
        assertEquals("HIGH", a.ratioErrorState);                          // 2.0 / 20 = 0.10 against 0.08: 25 % off
        assertEquals("OK", a.ratioLinkState);                             // SP = 0.08 x 20 exactly
        assertEquals("NOT_FOLLOWING", a.followState);
        assertTrue(a.flags.contains("RATIO_ERROR_HIGH"));
    }

    @Test
    public void withoutWildFlowOrRatioNothingIsJudged() {
        List<CplmNormalizedSample> slave = series(N, i -> sample("R1", i, 1.6, 1.6, 40, "CAS"));
        TypeAssessment a = run(structure("R1", "RATIO", "RATIO_SLAVE", null, null), slave, null);
        assertEquals("MISSING", a.signalState);
        assertEquals("WILD_FLOW_OR_RATIO_MISSING", a.reason);
        assertFalse(TypeVerdict.active(a));
    }

    @Test
    public void theControlErrorIsRejudgedOnTheSamplesAboveTheLimit() {
        CplmLoopDynamicsProfile p = CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC);
        TypeAssessment a = new TypeAssessment();
        a.kind = "RATIO";
        a.role = "RATIO_SLAVE";
        a.signalState = "OK";
        a.lowWildFlowShare = 0.4;
        a.spQuietShare = 1.0;
        a.ownMaskedSamples = 120;
        a.ownMaskedGoodErrorPct = 0.95;
        CplmGateResult r = new CplmGateResult();
        r.structure = a;
        r.gate2Status = "WARN";
        r.gate3Status = "WARN";
        TypeVerdict.finish(r, p);
        assertEquals("set point checks are off on a ratio slave", RoleVerdict.NA, r.gate2Status);
        assertEquals("PASS", r.gate3Status);
        a.ownMaskedSamples = 10;
        r.gate3Status = "WARN";
        TypeVerdict.finish(r, p);
        assertEquals(RoleVerdict.NA, r.gate3Status);
    }
}
