package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.structure.CauseRules.Cause;
import org.junit.Test;

import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * SME review R02, M1 (CHG-394): the speed ratio carries its estimation method and evidence authority. E19 (T08): equal
 * integral times coexist with a fivefold reference-response speed difference; T48: the 3 / 4 / 10 bands at and around
 * each boundary under both methods - same band, different authority.
 */
public class R02SpeedEvidenceTest {

    /** E19: reference-response T95 of a PI loop on Gp = 1/(10s+1) with Ti = 10 s: tau_ref = 10 / Kc, T95 = -ln(0.05) tau. */
    static double t95(double kc) {
        return -Math.log(0.05) * (10.0 / kc);
    }

    static List<CplmNormalizedSample> withTi(List<CplmNormalizedSample> in, Double ti) {
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (CplmNormalizedSample s : in) {
            CplmNormalizedSample c = s.copy();
            c.i = ti;
            out.add(c);
        }
        return out;
    }

    static PairAssessment slaveSide(List<List<CplmNormalizedSample>> p, String ratioJson) {
        String json = ratioJson == null ? PairEvaluatorTest.SLAVE
                : PairEvaluatorTest.SLAVE.replace("\"partners\":", "\"speedRatio\":" + ratioJson + ",\"partners\":");
        CplmLoopStructure st = PairEvaluatorTest.structure(PairEvaluatorTest.S, json);
        Map<String, List<CplmNormalizedSample>> peers = new HashMap<>();
        peers.put(PairEvaluatorTest.M, p.get(0));
        return PairEvaluator.evaluate(PairEvaluatorTest.S, st, p.get(1), peers, PairEvaluatorTest.T0, PairEvaluatorTest.END, "4h",
                null, PairHealthInput.NONE);
    }

    @Test
    public void e19_equalTiIsNotEqualSpeed_theProxyIsProvisionalAndNeverConfirms() {
        assertEquals(29.95732273554, t95(1), 1e-9);
        assertEquals(5.991464547108, t95(5), 1e-9);
        double modelRatio = t95(1) / t95(5);
        assertEquals("reference-response ratio", 5.0, modelRatio, 1e-12);

        List<List<CplmNormalizedSample>> p = PairEvaluatorTest.pair((i, n) -> new String[]{"CAS", "AUT"}, 0);
        p.set(0, withTi(p.get(0), 10.0));
        p.set(1, withTi(p.get(1), 10.0));
        PairAssessment proxy = slaveSide(p, null);
        assertEquals("Ti-only ratio", 1.0, proxy.speedRatio, 1e-12);
        assertEquals("POOR", proxy.speedRatioState);
        assertEquals(SpeedEvidence.TI_PROXY, proxy.speedEstimationMethod);
        assertEquals(SpeedEvidence.PROVISIONAL, proxy.speedEvidenceAuthority);
        assertEquals(SpeedEvidence.POLICY, proxy.speedThresholdPolicy);

        String validated = "{\"value\":" + modelRatio + ",\"state\":\"GOOD\",\"basis\":\"MODEL\",\"reason\":null,\"atMs\":1,"
                + "\"innerModelState\":\"VALIDATED\",\"outerModelState\":\"VALIDATED\"}";
        PairAssessment model = slaveSide(p, validated);
        assertEquals(5.0, model.speedRatio, 1e-12);
        assertEquals("GOOD", model.speedRatioState);
        assertEquals(SpeedEvidence.IDENTIFIED_MODEL, model.speedEstimationMethod);
        assertEquals("VALIDATED", model.speedModelQuality);
        assertEquals(SpeedEvidence.CONFIRMING, model.speedEvidenceAuthority);

        // the proxy alone never confirms the structural cause: a POOR provisional ratio is a candidate only
        PairAssessment a = CauseRulesTest.everything();
        a.masterBadShare = 0;
        a.slaveVpState = "NO_VP";
        a.slaveCyclesAlone = "FALSE";
        a.slaveLimited = false;
        a.slavePeriodS = 900;
        a.speedRatioState = "POOR";
        a.speedEstimationMethod = SpeedEvidence.TI_PROXY;
        a.speedEvidenceAuthority = SpeedEvidence.PROVISIONAL;
        CauseRules.decide(a, PairHealthInput.NONE, 0, 1, () -> false);
        assertNotEquals(Cause.TOO_CLOSE_IN_SPEED.name(), a.cause);
        assertTrue(a.unresolved);
        PairHypothesis h = PairHypothesis.find(java.util.Arrays.asList(a.hypotheses), "TOO_CLOSE_IN_SPEED");
        assertEquals(PairHypothesis.CANDIDATE, h.status);
        assertTrue(java.util.Arrays.asList(h.contradicting).contains("PROVISIONAL_SPEED_EVIDENCE"));
    }

    @Test
    public void t48_boundariesUnderBothMethods_sameBandDifferentAuthority() {
        double[] r = {2.999, 3.0, 3.001, 3.999, 4.0, 4.001, 9.999, 10.0, 10.001};
        String[] band = {"POOR", "POOR", "ACCEPTABLE", "ACCEPTABLE", "GOOD", "GOOD", "GOOD", "GOOD", "GOOD"};
        boolean[] preferred = {false, false, false, false, false, false, false, true, true};
        for (int k = 0; k < r.length; k++) {
            assertEquals("band " + r[k], band[k], SpeedEvidence.band(r[k]));
            assertEquals("preferred " + r[k], preferred[k], SpeedEvidence.preferred(r[k]));
            PairAssessment model = new PairAssessment();
            SpeedEvidence.model(model, r[k], "VALIDATED", "VALIDATED");
            List<CplmNormalizedSample> m = new ArrayList<>(), s = new ArrayList<>();
            m.add(ti(r[k]));
            s.add(ti(1.0));
            PairAssessment proxy = new PairAssessment();
            SpeedEvidence.tiProxy(proxy, m, s);
            assertEquals(r[k], proxy.speedRatio, 0);
            assertEquals("same value, same band " + r[k], model.speedRatioState, proxy.speedRatioState);
            assertEquals(SpeedEvidence.CONFIRMING, model.speedEvidenceAuthority);
            assertEquals(SpeedEvidence.PROVISIONAL, proxy.speedEvidenceAuthority);
            assertTrue(SpeedEvidence.confirms(model));
            assertFalse(SpeedEvidence.confirms(proxy));
        }
        assertEquals("NOT_RESOLVABLE", SpeedEvidence.band(Double.NaN));
        assertEquals("NOT_RESOLVABLE", SpeedEvidence.band(0));
        // an unvalidated (candidate) or unstated model is provisional too
        PairAssessment cand = new PairAssessment();
        SpeedEvidence.model(cand, 2.0, "VALIDATED", "CANDIDATE");
        assertEquals("CANDIDATE", cand.speedModelQuality);
        assertEquals(SpeedEvidence.PROVISIONAL, cand.speedEvidenceAuthority);
        PairAssessment unstated = new PairAssessment();
        SpeedEvidence.model(unstated, 2.0, null, null);
        assertEquals("UNKNOWN", unstated.speedModelQuality);
        assertEquals(SpeedEvidence.PROVISIONAL, unstated.speedEvidenceAuthority);
    }

    static CplmNormalizedSample ti(Double v) {
        CplmNormalizedSample x = new CplmNormalizedSample();
        x.i = v;
        return x;
    }

    @Test
    public void aMissingZeroDisabledOrAmbiguousTiIsUnavailableNotAFault() {
        Object[][] cases = {
                {new Double[]{null}, "MASTER_TI_MISSING_OR_ZERO"},
                {new Double[]{0.0}, "MASTER_TI_MISSING_OR_ZERO"},
                {new Double[]{10000.0}, "MASTER_TI_DISABLED"},
                {new Double[]{10.0, 600.0, 600.0}, "MASTER_TI_UNIT_AMBIGUOUS"},
        };
        for (Object[] c : cases) {
            List<CplmNormalizedSample> m = new ArrayList<>(), s = new ArrayList<>();
            for (Double v : (Double[]) c[0]) m.add(ti(v));
            s.add(ti(20.0));
            PairAssessment a = new PairAssessment();
            SpeedEvidence.tiProxy(a, m, s);
            assertEquals(SpeedEvidence.UNAVAILABLE, a.speedEstimationMethod);
            assertEquals(SpeedEvidence.NONE, a.speedEvidenceAuthority);
            assertEquals(c[1], a.speedUnavailableReason);
            assertEquals("no ratio, no band", "NOT_RESOLVABLE", a.speedRatioState);
            assertTrue(Double.isNaN(a.speedRatio));
        }
    }

    @Test
    public void theEnvelopeCarriesTheModelStates() {
        String r = "{\"value\":2.5,\"state\":\"POOR\",\"basis\":\"MODEL\",\"reason\":null,\"atMs\":1,"
                + "\"innerModelState\":\"validated\",\"outerModelState\":\"CANDIDATE\"}";
        CplmLoopStructure.Membership m = CplmLoopStructureParser.parse(PairEvaluatorTest.M, PairEvaluatorTest.MASTER.replace(
                "\"partners\":", "\"speedRatio\":" + r + ",\"partners\":"), null).memberships[0];
        assertEquals("VALIDATED", m.speedRatioInnerModelState);
        assertEquals("CANDIDATE", m.speedRatioOuterModelState);
        CplmLoopStructure.Membership none = CplmLoopStructureParser.parse(PairEvaluatorTest.M, PairEvaluatorTest.MASTER, null).memberships[0];
        assertNull(none.speedRatioInnerModelState);
    }
}
