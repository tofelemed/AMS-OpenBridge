package com.ams.flink.cplm;

import com.ams.flink.cplm.condition.ConditionEvent;
import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.fusion.FusionSideInput;
import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.health.LoopHealthContextRecord;
import org.apache.flink.api.common.state.MapState;
import org.apache.flink.api.common.state.MapStateDescriptor;
import org.apache.flink.api.common.typeinfo.TypeHint;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.KeyedStateBackend;
import org.apache.flink.runtime.state.VoidNamespace;
import org.apache.flink.runtime.state.VoidNamespaceSerializer;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.streaming.api.operators.AbstractStreamOperator;
import org.apache.flink.streaming.api.operators.co.KeyedCoProcessOperator;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.KeyedTwoInputStreamOperatorTestHarness;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;

/**
 * CHG-232: the Gate Fusion job's step for one long result - fuse, temporal persistence, the family history kept per
 * window kind - is {@link FusionStep#apply}, the same code the bounded recalculation job calls. The real operator's
 * output (through a harness) equals direct calls on the same inputs in the same order, the history it keeps equals the
 * returned {@code nextFamilies}, and the history is trimmed to its look-back.
 */
public class FusionStepTest {
    private static final String L1 = "L1";
    private static final long HOUR = 3_600_000L;
    private static final long GRID_MS = 120_000L;
    private static final long T0 = Instant.parse("2026-11-20T00:00:00Z").toEpochMilli();
    private static final List<String> FUSED = Arrays.asList("12h", "24h");     // the operator's default kinds
    /** Final review C (M2): the digest of the operator's verdicts over {@link #scenario()} (see FrozenOutput). R02 re-freeze: workstream D
     *  (eligibility map, null metrics, disjoint persistence) gave 9205c312...; workstream E (CHG-416) then publishes the G9 counts
     *  (corner_score_raw / _qualified, valid_turning_angles) of all 10 verdicts and the G7 counts of verdict 3 null - their gate
     *  was NOT_EVALUATED, so the old 0 meant "not counted" (4b43c66a...). CHG-457: 8 of the 10 verdicts keep their diagnosis and
     *  get the limited oscillation / effort family scores (0.54, with FEW_PERIODS and EFFORT_NOT_SCALED); the other 2 are equal. */
    private static final String FUSION_OUTPUT_SHA256 = "8674e9f9c88609e42d98451f8124cdd84eb23c6b65ded1a7ae6602e1bb852922";

    private static CplmLoopDynamicsProfile fic() {
        return CplmLoopDynamicsProfile.forClass(CplmLoopDynamicsProfile.LoopClass.FIC);
    }

    /** A stiction-shaped long result (CONFIRMED before the persistence cap), with its aligned short slice. */
    private static CplmLongDiagnosticsResult stiction(String kind, long end, CplmLoopDynamicsProfile profile) {
        CplmShortFeatureResult s = new CplmShortFeatureResult();
        s.loopId = L1; s.loopType = "FIC"; s.windowKind = kind; s.windowEndMs = end;
        s.sampleCount = 720; s.expectedSampleCount = 720; s.completeness = 1.0; s.autoPct = 0.99;
        s.gate0Status = "PASS"; s.gate1Status = "PASS"; s.gate2Status = "PASS"; s.gate2rStatus = "PASS";
        s.operatingRegionValid = true; s.gate3Status = "PASS"; s.gate4Status = "STRONG"; s.sufficientData = true;
        s.goodErrorPct = 0.8; s.effortRatio = 8; s.reversalCount = 10;

        CplmLongDiagnosticsResult l = new CplmLongDiagnosticsResult();
        l.loopId = L1; l.loopType = "FIC"; l.windowKind = kind; l.windowStartMs = end - 12 * HOUR; l.windowEndMs = end;
        l.sampleCount = 1000; l.samplePeriodSec = 1; l.gate10Status = "PASS"; l.gate11Status = "PASS"; l.freezeIndexS = 0;
        l.acfRegularity = 1; l.fftPeakRatio = 1; l.triangularity = 1; l.horchOddness = 0.9; l.cornerScoreQualified = 0.8;
        l.phaseAreaNormPerCycle = 0.5; l.opRangePct = 12; l.effortRatio = 8; l.periodStatus = "VALID"; l.completedCycles = 20;
        l.gate5Status = "WARN"; l.gate6Status = "WARN"; l.gate7Status = "STRONG"; l.gate8Status = "STRONG";
        l.hasVp = true; l.vpEligibleSamples = 17_280; l.vpNonFollowingDwellS = 120;
        l.alignedShort = s;
        l.resolvedProfile = profile;
        return l;
    }

    /** A long result computed from oscillating samples, read back the way the fusion job's source parses it. */
    private static CplmLongDiagnosticsResult sampled(String kind, long end) {
        List<CplmNormalizedSample> samples = new ArrayList<>();
        int i = 0;
        for (long ts = end - 12 * HOUR; ts < end; ts += GRID_MS, i++) {
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.loopId = L1; s.loopType = "FIC"; s.site = "hdpe"; s.gridSeconds = (int) (GRID_MS / 1000);
            s.eventTsMs = ts; s.ingestTsMs = ts + 300; s.sp = 50;
            s.pv = 50 + Math.sin(i * 2 * Math.PI / 15.0) * 4;
            s.op = 40 + Math.sin(i * 2 * Math.PI / 15.0 + 0.8) * 3;
            s.mode = "AUTO"; s.quality = "GOOD";
            samples.add(s);
        }
        CplmLongDiagnosticsResult r = CplmGateEngine.computeLongDiagnostics(samples, end - 12 * HOUR, end, kind);
        r.alignedShort = CplmGateEngine.computeShortFeatures(samples, end - 12 * HOUR, end, kind);
        LongBufferCoverage.stamp(r, end - 20 * HOUR);
        return CplmLongDiagnosticsResult.fromJson(r.toJson());
    }

    private static ConditionEvent condition(String kind, String state, long at) {
        ConditionEvent e = new ConditionEvent();
        e.loopId = L1; e.gate = "G11"; e.kind = kind; e.state = state;
        e.startMs = at; e.lastMs = at + 600_000L; e.durationS = 600; e.emittedAtMs = e.lastMs;
        return e;
    }

    private static LoopHealthContextRecord health(String role, String eligibility) {
        LoopHealthContextRecord r = new LoopHealthContextRecord();
        r.loopId = L1; r.role = role; r.deviceId = "TT-" + role; r.bindingId = "b-" + role;
        r.eligibility = eligibility; r.descriptiveEligibility = eligibility; r.reason = "DRIFT";
        r.hasInterval = true; r.fromMs = T0; r.activeFlags = Collections.singletonList("DRIFT");
        r.collectionState = "VERIFIED"; r.measurementImpact = "VALID"; r.healthStateId = "hs-" + role; r.revision = 1;
        r.emittedAtMs = T0;
        return r;
    }

    /** The records in arrival order: long results (input 1) and side inputs (input 2), built fresh for each side
     *  (CHG-232 3.2b: LiveEvidenceEmissionTest feeds the same records). */
    static List<Object> scenario() {
        long t = T0;
        CplmLongDiagnosticsResult noShort = stiction("24h", t + 6 * HOUR, fic());
        noShort.alignedShort = null;                                      // fused as insufficient, never dropped
        CplmLongDiagnosticsResult stepAndPeers = stiction("24h", t + 7 * HOUR, fic());
        stepAndPeers.observabilityFlags.addAll(Arrays.asList("HAS_STEP_TEST", "HAS_PEER_LINKS"));
        return Arrays.asList(
                health("PV", "LIMITED"),
                stiction("12h", t + HOUR, fic()),
                stiction("24h", t + HOUR, fic()),
                condition("FREEZE", "OPEN", t + HOUR),
                stiction("12h", t + 2 * HOUR, fic()),
                condition("FREEZE", "CLOSED", t + 2 * HOUR),
                sampled("12h", t + 3 * HOUR),
                stiction("12h", t + 4 * HOUR, null),                       // no carried profile: the loop type's default
                stiction("4h", t + 4 * HOUR, fic()),                       // not a fused kind: skipped
                stiction("12h", t + 5 * HOUR, fic()),
                stiction("12h", t + 6 * HOUR, fic()),
                noShort,
                stiction("12h", t + 7 * HOUR, fic()),
                stepAndPeers);
    }

    private static Map<String, List<String>> liveHistory(
            KeyedTwoInputStreamOperatorTestHarness<String, CplmLongDiagnosticsResult, FusionSideInput, CplmGateResult> h) throws Exception {
        KeyedStateBackend<String> b = ((AbstractStreamOperator<?>) h.getOperator()).getKeyedStateBackend();
        b.setCurrentKey(L1);
        MapState<String, List<String>> st = b.getPartitionedState(VoidNamespace.INSTANCE, VoidNamespaceSerializer.INSTANCE,
                new MapStateDescriptor<>("family-history-by-kind", TypeInformation.of(String.class),
                        TypeInformation.of(new TypeHint<List<String>>() {})));
        Map<String, List<String>> out = new HashMap<>();
        for (Map.Entry<String, List<String>> e : st.entries()) out.put(e.getKey(), new ArrayList<>(e.getValue()));
        return out;
    }

    @Test
    public void apply_equals_live_processElement1() throws Exception {
        List<String> live = new ArrayList<>();
        Map<String, List<String>> liveHistory;
        try (KeyedTwoInputStreamOperatorTestHarness<String, CplmLongDiagnosticsResult, FusionSideInput, CplmGateResult> h =
                     new KeyedTwoInputStreamOperatorTestHarness<>(new KeyedCoProcessOperator<>(new CplmGateFusionStreamJob.GateFusionProcess()),
                             l -> l.loopId, s -> s.loopId(), Types.STRING)) {
            h.setStateBackend(new HashMapStateBackend());
            h.open();
            for (Object o : scenario()) {
                if (o instanceof ConditionEvent) h.processElement2(new StreamRecord<>(FusionSideInput.of((ConditionEvent) o), 0L));
                else if (o instanceof LoopHealthContextRecord) h.processElement2(new StreamRecord<>(FusionSideInput.of((LoopHealthContextRecord) o), 0L));
                else h.processElement1(new StreamRecord<>((CplmLongDiagnosticsResult) o, ((CplmLongDiagnosticsResult) o).windowEndMs));
            }
            for (CplmGateResult g : h.extractOutputValues()) live.add(g.toJson());
            liveHistory = liveHistory(h);
        }

        // the same records, straight through FusionStep; the side inputs kept the way the operator keeps them
        List<String> direct = new ArrayList<>();
        Map<String, ConditionEvent> open = new HashMap<>();
        Map<String, LoopHealthContextRecord> health = new HashMap<>();
        Map<String, List<String>> history = new HashMap<>();
        for (Object o : scenario()) {
            if (o instanceof ConditionEvent) {
                ConditionEvent c = (ConditionEvent) o;
                if ("CLOSED".equals(c.state)) open.remove(c.kind); else open.put(c.kind, c);
            } else if (o instanceof LoopHealthContextRecord) {
                health.put(((LoopHealthContextRecord) o).role, (LoopHealthContextRecord) o);
            } else {
                CplmLongDiagnosticsResult l = (CplmLongDiagnosticsResult) o;
                if (!FUSED.contains(l.windowKind)) continue;
                FusionStep.Outcome step = FusionStep.apply(l, history.get(l.windowKind), OpenConditions.of(new HashMap<>(open)),
                        HealthLanes.of(new HashMap<>(health)), FusionStep.profileFor(l));
                history.put(l.windowKind, step.nextFamilies());
                direct.add(step.result().toJson());
            }
        }

        assertEquals("as many verdicts (11 long results, the 4h one skipped)", 10, live.size());
        assertEquals(live.size(), direct.size());
        for (int i = 0; i < live.size(); i++) assertEquals("verdict " + i, live.get(i), direct.get(i));
        assertEquals("the operator keeps nextFamilies", history, liveHistory);
        // final review C (M2): both sides run apply() now - the frozen output pins the calculation itself
        assertEquals("the Fusion job's verdicts, frozen (FrozenOutput)", FUSION_OUTPUT_SHA256, FrozenOutput.digest(live));

        // the scenario really exercised persistence: capped windows. CHG-421 (R02 15.1): its 12 h windows end an hour apart,
        // so they all overlap - one independent vote, never a satisfied repeat (the disjoint case: R02WorkstreamDFusionTest)
        assertTrue(live.stream().anyMatch(j -> j.contains("PERSISTENCE_CAP")));
        assertTrue(live.stream().noneMatch(j -> j.contains("\"persistence_satisfied\":true") && !j.contains("\"selected_family\":\"NONE\"")
                && !j.contains("\"selected_family\":null")));
        java.util.Set<String> windows = new java.util.HashSet<>();
        for (String e : history.get("12h")) {
            com.ams.flink.cplm.fusion.PersistenceHistory.Entry x = com.ams.flink.cplm.fusion.PersistenceHistory.decode(e);
            assertTrue("every entry carries its window: " + e, x != null && windows.add(x.startMs + "-" + x.endMs));
        }
    }

    @Test
    public void history_keeps_the_family_before_the_cap_and_is_trimmed() {
        CplmLoopDynamicsProfile p = fic();
        CplmLongDiagnosticsResult l = stiction("12h", T0 + HOUR, p);
        FusionStep.Outcome first = FusionStep.apply(l, null, OpenConditions.none(), HealthLanes.none(), p);
        assertTrue("a single window is capped", first.result().observabilityFlags.contains("PERSISTENCE_CAP"));
        String own = com.ams.flink.cplm.fusion.PersistenceHistory.encode("stiction", T0 + HOUR - 12 * HOUR, T0 + HOUR);
        assertEquals("the history keeps the family the cap hid, with its window (CHG-421)", Collections.singletonList(own),
                first.nextFamilies());

        // CHG-421 / CHG-457: kept for the look-back (the 96 h that end with this window), not by count; legacy entries without a
        // window are dropped
        String old = com.ams.flink.cplm.fusion.PersistenceHistory.encode("CLEAR", T0 - 95 * HOUR, T0 - 83 * HOUR);
        String inSpan = com.ams.flink.cplm.fusion.PersistenceHistory.encode("stiction", T0 - 23 * HOUR, T0 - 11 * HOUR);
        List<String> prior = new ArrayList<>(Arrays.asList("NONE", old, inSpan, own));
        p.persistenceWindows = 2;
        FusionStep.Outcome trimmed = FusionStep.apply(stiction("12h", T0 + 2 * HOUR, p), prior, OpenConditions.none(), HealthLanes.none(), p);
        assertEquals(Arrays.asList(inSpan, own, com.ams.flink.cplm.fusion.PersistenceHistory.encode("stiction", T0 + 2 * HOUR - 12 * HOUR,
                T0 + 2 * HOUR)), trimmed.nextFamilies());
        assertEquals("the input history is not changed", 4, prior.size());

        // a null profile falls back to the operator's own resolution (profileFor): the carried profile here
        FusionStep.Outcome resolved = FusionStep.apply(stiction("12h", T0 + 4 * HOUR, fic()), null, OpenConditions.none(), HealthLanes.none(), null);
        assertEquals(FusionStep.apply(stiction("12h", T0 + 4 * HOUR, fic()), null, OpenConditions.none(), HealthLanes.none(), fic())
                .result().toJson(), resolved.result().toJson());
    }
}
