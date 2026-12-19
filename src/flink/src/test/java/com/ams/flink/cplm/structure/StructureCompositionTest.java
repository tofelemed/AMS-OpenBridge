package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.engine.VpTrackingMath;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.structure.Phase5Samples.*;
import static org.junit.Assert.*;

/**
 * R02 section 3 (CHG-408, item M8, T40): every structure a loop belongs to is judged; and R02 section 10 (CHG-401, item H3,
 * T16): the cascade pair's slave VP check and G14 compare a split slave's VP with its own valve's command (TIC10102).
 */
public class StructureCompositionTest {
    private static final int N = 200;

    private static String membership(String id, String kind, String role, String partners, String settings) {
        return "{\"structureId\":\"" + id + "\",\"kind\":\"" + kind + "\",\"role\":\"" + role + "\",\"partners\":[" + partners + "]"
                + (settings == null ? "" : ",\"settings\":" + settings) + "}";
    }

    private static CplmLoopStructure parse(String loop, String... memberships) {
        return CplmLoopStructureParser.parse(loop, "{\"version\":1,\"memberships\":[" + String.join(",", memberships) + "]}", null);
    }

    /** T40: a ratio slave that is also a feedforward's controlled loop and an override candidate: all three judged. */
    @Test
    public void t40EveryMembershipIsJudged() {
        CplmLoopStructure st = parse("F1",
                membership("o", "OVERRIDE", "CANDIDATE", partner("P2", "CANDIDATE"), "{\"selector\":\"LOW\"}"),
                membership("f", "FEEDFORWARD", "SLAVE", partner("Q1", "FF_INPUT"), null),
                membership("r", "RATIO", "RATIO_SLAVE", partner("W1", "WILD_FLOW"), "{\"ratio\":0.5,\"ratioBasis\":\"VOLUME\",\"ratioBias\":0}"));
        List<CplmNormalizedSample> own = series(N, i -> with(with(sample("F1", i, 10, 10, 40 + Math.sin(i / 9.0), "CAS"),
                MemberSignals.SEL, 1.0), MemberSignals.FF, Math.sin(i / 9.0)));
        List<CplmNormalizedSample> wild = series(N, i -> sample("W1", i, 20, 20, 50, "AUT"));
        TypeAssessment a = TypeEvaluator.evaluate("F1", st, own, Collections.singletonMap("W1", wild), START, end(N), null);
        assertEquals("the primary is the ratio (command path: SP source first)", "RATIO", a.kind);
        assertEquals(2, a.others.size());
        assertEquals("OVERRIDE", a.others.get(0).kind);
        assertEquals("FEEDFORWARD", a.others.get(1).kind);
        assertEquals("OK", a.ratioErrorState);
        assertNull(a.contextStatus);
        assertEquals(java.util.Arrays.asList("W1", "P2"), TypeEvaluator.wantedPartners("F1", st));
        // the feedforward explains the output: its mask applies although it is not the primary
        CplmGateResult r = new CplmGateResult();
        r.structure = a;
        r.gate7Status = "WARN";
        TypeVerdict.finish(r, null);
        assertTrue(r.observabilityFlags.contains("FF_DRIVES_OUTPUT"));
    }

    /** M8: a structure whose member signals did not arrive says so; the loop's local gates are left as they are. */
    @Test
    public void missingContextIsInsufficientStructureContext() {
        CplmLoopStructure st = parse("T1", membership("f", "FEEDFORWARD", "SLAVE", partner("Q1", "FF_INPUT"), null));
        TypeAssessment a = TypeEvaluator.evaluate("T1", st, series(N, i -> sample("T1", i, 10, 10, 40, "AUT")),
                Collections.emptyMap(), START, end(N), null);
        assertEquals("INSUFFICIENT_STRUCTURE_CONTEXT", a.contextStatus);
        CplmGateResult r = new CplmGateResult();
        r.structure = a;
        r.gate3Status = "PASS";
        r.gate4Status = "WARN";
        TypeVerdict.finish(r, null);
        assertFalse("the context status stays on the structure object", r.observabilityFlags.contains("INSUFFICIENT_STRUCTURE_CONTEXT"));
        assertEquals("PASS", r.gate3Status);
        assertEquals("WARN", r.gate4Status);
    }

    /** A cascade slave that is also a split-range controller (TIC10102): its VP never meets the whole output. */
    private static PairAssessment pairVp(String splitSettings, double vp) {
        CplmLoopStructure slave = parse("S1",
                membership("c", "CASCADE", "SLAVE", partner("M1", "MASTER"), null),
                membership("s", "SPLIT_RANGE", "MASTER", "", splitSettings));
        List<CplmNormalizedSample> s = new ArrayList<>(), m = new ArrayList<>();
        for (int i = 0; i < N; i++) {
            CplmNormalizedSample x = sample("S1", i, 50, 50, 75, "CAS");       // valve A (0-50) full, valve B (50-100) at 50 %
            x.vp = vp;
            x.loopStructure = slave;
            s.add(x);
            m.add(sample("M1", i, 50, 50, 50, "AUT"));
        }
        PairTimeline t = PairTimeline.of(s, m, START, end(N), Double.NaN);
        List<Integer> closed = new ArrayList<>();
        for (int i = 0; i < t.size(); i++) closed.add(i);
        PairAssessment a = new PairAssessment();
        PairMeasures.vp(a, t, new PairMeasures.Scale(), closed, null);
        return a;
    }

    @Test
    public void h3TheCascadeSlaveVpIsComparedWithItsOwnValveCommand() {
        String e06 = "{\"aClosedAt\":0,\"aOpenAt\":50,\"bClosedAt\":50,\"bOpenAt\":100,\"splitDeadBand\":0";
        assertEquals("D06 pending: no branch, no VP check", "VP_BRANCH_UNCONFIRMED", pairVp(e06 + "}", 50).slaveVpState);
        assertEquals("valve B at its own 50 % follows (the whole output is 75)", "VP_FOLLOWS",
                pairVp(e06 + ",\"vpBranch\":\"B\"}", 50).slaveVpState);
        assertEquals("VP_NOT_FOLLOWING", pairVp(e06 + ",\"vpBranch\":\"A\"}", 50).slaveVpState);
    }

    @Test
    public void h3G14ComparesTheVpWithItsOwnValveCommand() {
        CplmLoopStructure noBranch = parse("S1", membership("s", "SPLIT_RANGE", "MASTER", "",
                "{\"aClosedAt\":0,\"aOpenAt\":50,\"bClosedAt\":50,\"bOpenAt\":100}"));
        CplmLoopStructure branchB = parse("S1", membership("s", "SPLIT_RANGE", "MASTER", "",
                "{\"aClosedAt\":0,\"aOpenAt\":50,\"bClosedAt\":50,\"bOpenAt\":100,\"vpBranch\":\"B\"}"));
        List<CplmNormalizedSample> s = series(N, i -> sample("S1", i, 50, 50, 75, "AUT"));
        double[] op = new double[N];
        for (int i = 0; i < N; i++) { s.get(i).vp = 50.0; s.get(i).loopStructure = noBranch; op[i] = 75; }
        CplmLoopDynamicsProfile p = CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.TIC);
        assertEquals("no confirmed valve: no VP evidence for G14", 0, VpTrackingMath.compute(s, op, p, 5000).eligibleSamples);
        for (CplmNormalizedSample x : s) x.loopStructure = branchB;
        VpTrackingMath.VpTracking t = VpTrackingMath.compute(s, op, p, 5000);
        assertEquals(N, t.eligibleSamples);
        assertEquals("against valve B's 50 %, not the output's 75", 0.0, t.errorMeanPp, 1e-9);
        for (CplmNormalizedSample x : s) x.loopStructure = null;
        assertEquals("a standalone loop: against the output, as before", 25.0, VpTrackingMath.compute(s, op, p, 5000).errorMeanPp, 1e-9);
    }
}
