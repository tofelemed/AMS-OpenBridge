package com.ams.flink.cplm;

import com.ams.flink.cplm.condition.ConditionEvent;
import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.evidence.EvidenceEmission;
import com.ams.flink.cplm.evidence.EvidencePolicy;
import com.ams.flink.cplm.evidence.EvidenceThrottle;
import com.ams.flink.cplm.evidence.PlantClock;
import com.ams.flink.cplm.fusion.FusionSideInput;
import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.health.LoopHealthContextRecord;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.streaming.api.operators.KeyedProcessOperator;
import org.apache.flink.streaming.api.operators.co.KeyedCoProcessOperator;
import org.apache.flink.streaming.api.watermark.Watermark;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.KeyedOneInputStreamOperatorTestHarness;
import org.apache.flink.streaming.util.KeyedTwoInputStreamOperatorTestHarness;
import org.apache.flink.util.OutputTag;
import org.junit.Test;

import java.time.Instant;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collection;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeSet;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;

/**
 * CHG-232 (Task 3.2b): what the live Long and Fusion jobs put on the evidence topic for one result - its tier's
 * artifacts (capped as the policy says), the FINDING / BOUNDARY stamp, the manifest and chunk records at the result's
 * clock - is {@link EvidenceEmission}, the code the bounded recalculation job runs for its boundary sets. The real
 * operators' evidence side output (through a harness) equals, record for record and in order, what the shared code
 * gives for the same results when the operator's own decision (the policy, the throttle and its state) is replayed
 * beside it. The scenarios hit FINDING and BOUNDARY emissions, throttled windows, the cycle cap and chunked artifacts.
 */
public class LiveEvidenceEmissionTest {
    private static final ObjectMapper M = new ObjectMapper();
    private static final long MIN = 60_000L, HOUR = 60 * MIN, MARK = 15 * MIN;
    private static final long RETENTION = 24 * HOUR + 10 * MIN;                    // the Long job's memory horizon
    /** Marun's plant day (IR, 06:00) starts at 02:30Z. */
    private static final long BOUNDARY = Instant.parse("2026-11-21T02:30:00Z").toEpochMilli();
    private static final List<String> FUSED = Arrays.asList("12h", "24h");

    private static EvidencePolicy policy(EvidencePolicy.Mode mode, int maxCycles, long intervalMin, String zone, String dayStart) {
        return new EvidencePolicy(mode, maxCycles, intervalMin * MIN, PlantClock.parse(zone).withDayStart(dayStart),
                EvidencePolicy.parseKinds("12h,24h"));
    }

    /** A 2-min oscillation on a 10 s grid (LongBoundaryEmissionTest's loop): every long gate has something to show. */
    private static CplmNormalizedSample sample(long ts, int i) {
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = "L1";
        s.loopType = "FIC";
        s.site = "hdpe";
        s.gridSeconds = 10;
        s.eventTsMs = ts;
        s.ingestTsMs = ts + 300;
        s.sp = 50;
        s.pv = 50 + Math.sin(i * 2 * Math.PI / 12.0) * 4 + 0.3 * Math.sin(i * 0.37);
        s.op = 40 + Math.sin(i * 2 * Math.PI / 12.0 + 0.8) * 3;
        s.mode = "AUTO";
        s.quality = "GOOD";
        return s;
    }

    /** 02:30Z - 2 h to 02:30Z + 1 h, built fresh for each side so the harness and the replay never share an instance. */
    private static List<CplmNormalizedSample> samples() {
        List<CplmNormalizedSample> out = new ArrayList<>();
        int i = 0;
        for (long ts = BOUNDARY - 2 * HOUR; ts <= BOUNDARY + HOUR; ts += 10_000L, i++) out.add(sample(ts, i));
        return out;
    }

    private static <T> List<String> values(Collection<StreamRecord<T>> side) {
        List<String> out = new ArrayList<>();
        if (side != null) for (StreamRecord<T> r : side) out.add(String.valueOf(r.getValue()));
        return out;
    }

    @Test
    public void long_operator_evidence_equals_the_shared_emission() throws Exception {
        for (EvidencePolicy p : Arrays.asList(policy(EvidencePolicy.Mode.ALL, 3, 60, "IR", "06:00"),
                policy(EvidencePolicy.Mode.EPISODES, 12, 45, "UTC", "02:30"))) {
            List<String> live;
            List<CplmNormalizedSample> fed = samples();
            try (KeyedOneInputStreamOperatorTestHarness<String, CplmNormalizedSample, CplmLongDiagnosticsResult> h =
                         new KeyedOneInputStreamOperatorTestHarness<>(new KeyedProcessOperator<>(
                                 new CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction(p)), x -> x.loopId, Types.STRING)) {
                h.setStateBackend(new HashMapStateBackend());
                h.open();
                for (CplmNormalizedSample s : fed) {
                    h.processElement(new StreamRecord<>(s, s.eventTsMs));
                    h.processWatermark(new Watermark(s.eventTsMs - 1));
                }
                live = values(h.getSideOutput(CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction.EVIDENCE));
            }
            List<CplmNormalizedSample> replay = samples();
            long first = (replay.get(0).eventTsMs / MARK + 1) * MARK;            // the first timer the operator set
            long last = replay.get(replay.size() - 1).eventTsMs - 1;             // the last watermark
            List<String> expected = expectedLong(replay, p, first, last - Math.floorMod(last, MARK));
            assertEquals(p.mode + ": as many records", expected.size(), live.size());
            for (int i = 0; i < live.size(); i++) assertEquals(p.mode + " record " + i, expected.get(i), live.get(i));
            Set<String> reasons = reasons(live);
            assertTrue(p.mode + ": a boundary record and a finding: " + reasons,
                    reasons.contains("BOUNDARY|12h") && reasons.contains("BOUNDARY|24h") && reasons.contains("FINDING|4h"));
            assertTrue("chunked artifacts", live.stream().anyMatch(j -> j.contains("\"record_kind\":\"EVIDENCE_CHUNK\"")));
            if (p.maxCycles == 3) assertTrue("the cycle cap ran", live.stream().anyMatch(j -> j.contains("\"artifact_kind\":\"cycle_scores\"")));
        }
    }

    /** The operator's onTimer decision, replayed per kind, with the shared emission for what it emits. */
    private static List<String> expectedLong(List<CplmNormalizedSample> fed, EvidencePolicy p, long firstMark, long lastMark) {
        Map<String, String> lastSig = new HashMap<>();
        Map<String, Long> lastMs = new HashMap<>();
        List<String> out = new ArrayList<>();
        long coverage = fed.get(0).eventTsMs;
        for (long mark = firstMark; mark <= lastMark; mark += MARK) {
            List<CplmNormalizedSample> memory = new ArrayList<>();
            for (CplmNormalizedSample s : fed) if (s.eventTsMs >= mark - RETENTION && s.eventTsMs < mark) memory.add(s);
            for (CplmLongDiagnosticsResult r : LongMarkCalculator.compute("L1", memory, Collections.emptyList(), mark, null, coverage)) {
                String sig = EvidenceThrottle.signature(r);
                boolean boundary = p.boundary(r.windowKind, mark);
                EvidenceThrottle.Action a = EvidenceThrottle.action(boundary, p.emit(r), lastSig.get(r.windowKind),
                        lastMs.get(r.windowKind), sig, mark, p.minIntervalMs);
                if (a == EvidenceThrottle.Action.CLEAR) lastSig.remove(r.windowKind);
                if (a == EvidenceThrottle.Action.CLEAR || a == EvidenceThrottle.Action.SKIP) continue;
                int n = EvidenceEmission.emit(EvidenceEmission.longArtifacts(r, boundary, mark, p), M, mark, out::add);
                if (EvidenceThrottle.recordsState(n)) {
                    lastSig.put(r.windowKind, sig);
                    lastMs.put(r.windowKind, mark);
                }
            }
        }
        return out;
    }

    @Test
    public void fusion_operator_evidence_equals_the_shared_emission() throws Exception {
        // UTC, plant day 07:00: FusionStepTest's 07:00 verdicts (12h and 24h) are boundaries; a 90-min interval skips some
        for (EvidencePolicy p : Arrays.asList(policy(EvidencePolicy.Mode.ALL, 12, 90, "UTC", "07:00"),
                policy(EvidencePolicy.Mode.EPISODES, 12, 90, "UTC", "07:00"))) {
            List<String> live;
            OutputTag<String> tag = CplmGateFusionStreamJob.GateFusionProcess.EVIDENCE;
            try (KeyedTwoInputStreamOperatorTestHarness<String, CplmLongDiagnosticsResult, FusionSideInput, CplmGateResult> h =
                         new KeyedTwoInputStreamOperatorTestHarness<>(new KeyedCoProcessOperator<>(
                                 new CplmGateFusionStreamJob.GateFusionProcess(new HashSet<>(FUSED), p)), l -> l.loopId, s -> s.loopId(), Types.STRING)) {
                h.setStateBackend(new HashMapStateBackend());
                h.open();
                for (Object o : FusionStepTest.scenario()) {
                    if (o instanceof ConditionEvent) h.processElement2(new StreamRecord<>(FusionSideInput.of((ConditionEvent) o), 0L));
                    else if (o instanceof LoopHealthContextRecord) h.processElement2(new StreamRecord<>(FusionSideInput.of((LoopHealthContextRecord) o), 0L));
                    else h.processElement1(new StreamRecord<>((CplmLongDiagnosticsResult) o, ((CplmLongDiagnosticsResult) o).windowEndMs));
                }
                live = values(h.getSideOutput(tag));
            }
            List<String> expected = expectedFusion(p);
            assertEquals(p.mode + ": as many records", expected.size(), live.size());
            for (int i = 0; i < live.size(); i++) assertEquals(p.mode + " record " + i, expected.get(i), live.get(i));
            assertTrue("the G15 decision record", live.stream().anyMatch(j -> j.contains("\"artifact_kind\":\"decision_record\"")));
            if (p.mode == EvidencePolicy.Mode.ALL) {
                // 12h: 01:00 out, 02:00 held (60 < 90 min), 03:00 out, 04:00 held, 05:00 out, 06:00 held, 07:00 the boundary
                assertEquals(new TreeSet<>(Arrays.asList("FINDING|12h|1", "FINDING|12h|3", "FINDING|12h|5", "BOUNDARY|12h|7",
                        "FINDING|24h|1", "FINDING|24h|6", "BOUNDARY|24h|7")), emissions(live));
            }
        }
    }

    /** The fusion operator's processElement1 + emitEvidence, replayed: FusionStep, the side inputs, the throttle per kind. */
    private static List<String> expectedFusion(EvidencePolicy p) {
        Map<String, ConditionEvent> open = new HashMap<>();
        Map<String, LoopHealthContextRecord> health = new HashMap<>();
        Map<String, List<String>> history = new HashMap<>();
        Map<String, String> lastSig = new HashMap<>();
        Map<String, Long> lastMs = new HashMap<>();
        List<String> out = new ArrayList<>();
        for (Object o : FusionStepTest.scenario()) {
            if (o instanceof ConditionEvent) {
                ConditionEvent c = (ConditionEvent) o;
                if ("CLOSED".equals(c.state)) open.remove(c.kind); else open.put(c.kind, c);
                continue;
            }
            if (o instanceof LoopHealthContextRecord) {
                health.put(((LoopHealthContextRecord) o).role, (LoopHealthContextRecord) o);
                continue;
            }
            CplmLongDiagnosticsResult l = (CplmLongDiagnosticsResult) o;
            if (!FUSED.contains(l.windowKind)) continue;
            FusionStep.Outcome step = FusionStep.apply(l, history.get(l.windowKind), OpenConditions.of(new HashMap<>(open)),
                    HealthLanes.of(new HashMap<>(health)), FusionStep.profileFor(l));
            history.put(l.windowKind, step.nextFamilies());
            CplmGateResult fused = step.result();
            String kind = fused.windowKind, sig = EvidenceThrottle.signature(fused);
            boolean boundary = p.boundary(kind, fused.windowEndMs);
            EvidenceThrottle.Action a = EvidenceThrottle.action(boundary, p.emit(fused), lastSig.get(kind), lastMs.get(kind), sig,
                    fused.windowEndMs, p.minIntervalMs);
            if (a == EvidenceThrottle.Action.CLEAR) lastSig.remove(kind);
            if (a == EvidenceThrottle.Action.CLEAR || a == EvidenceThrottle.Action.SKIP) continue;
            int n = EvidenceEmission.emit(EvidenceEmission.fusionArtifacts(fused, boundary, p), M, fused.windowEndMs, out::add);
            if (EvidenceThrottle.recordsState(n)) {
                lastSig.put(kind, sig);
                lastMs.put(kind, fused.windowEndMs);
            }
        }
        return out;
    }

    /** reason|kind of every manifest. */
    private static Set<String> reasons(List<String> records) throws Exception {
        Set<String> out = new TreeSet<>();
        for (String j : records) {
            JsonNode n = M.readTree(j);
            if (!"EVIDENCE_MANIFEST".equals(n.path("record_kind").asText())) continue;
            out.add(n.path("provenance").path("emission_reason").asText() + "|" + n.path("provenance").path("window_kind").asText());
        }
        return out;
    }

    /** reason|kind|hours after FusionStepTest's T0 of every manifest. */
    private static Set<String> emissions(List<String> records) throws Exception {
        long t0 = Instant.parse("2026-11-20T00:00:00Z").toEpochMilli();
        Set<String> out = new TreeSet<>();
        for (String j : records) {
            JsonNode n = M.readTree(j);
            if (!"EVIDENCE_MANIFEST".equals(n.path("record_kind").asText())) continue;
            JsonNode prov = n.path("provenance");
            out.add(prov.path("emission_reason").asText() + "|" + prov.path("window_kind").asText() + "|"
                    + (n.path("emitted_at_ms").asLong() - t0) / HOUR);
        }
        return out;
    }
}
