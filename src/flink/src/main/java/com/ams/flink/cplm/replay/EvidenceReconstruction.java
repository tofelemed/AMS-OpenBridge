package com.ams.flink.cplm.replay;

import com.ams.flink.cplm.CplmGateEngine;
import com.ams.flink.cplm.CplmGateFusionEngine;
import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.CplmShortFeatureResult;
import com.ams.flink.cplm.evidence.EvidenceArtifact;
import com.ams.flink.cplm.evidence.EvidenceKafkaRecords;
import com.ams.flink.cplm.evidence.FusionArtifacts;
import com.ams.flink.cplm.evidence.LongArtifacts;
import com.ams.flink.cplm.evidence.ShortArtifacts;
import com.ams.flink.cplm.structure.SupportScope;
import org.apache.flink.api.common.state.ListState;
import org.apache.flink.api.common.state.ListStateDescriptor;
import org.apache.flink.api.common.state.ValueState;
import org.apache.flink.api.common.state.ValueStateDescriptor;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.configuration.Configuration;
import org.apache.flink.streaming.api.functions.KeyedProcessFunction;
import org.apache.flink.util.Collector;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

/**
 * v2.5 Task 2C.2 (spec §3.3, NR-057): EVIDENCE_RECONSTRUCTION - rebuild ONE method run's
 * artifacts over exactly its support. The same calculators run over the same window with the
 * same profile, so the run identity (loop | window | bundle hash | revisions) is the original
 * one and the artifacts attach to the original verdict, which is never rewritten. The tier is
 * chosen from the gate; G12 is event-keyed and refused (its job owns its evidence).
 */
public final class EvidenceReconstruction extends KeyedProcessFunction<String, CplmNormalizedSample, String> {
    private static final long serialVersionUID = 1L;
    private static final List<String> SHORT = Arrays.asList("G0", "G1", "G2", "G2r", "G3", "G4");
    private static final List<String> LONG = Arrays.asList("G5", "G6", "G7", "G8", "G9", "G10", "G11");
    private static final List<String> FUSION = Arrays.asList("G13", "G14", "G15");

    /** What to rebuild: the run's id, gate, window kind and exact support. */
    public static final class Target implements Serializable {
        private static final long serialVersionUID = 1L;
        public final String methodRunId, gate, windowKind;
        public final long fromMs, toMs;

        public Target(String methodRunId, String gate, String windowKind, long fromMs, long toMs) {
            this.methodRunId = methodRunId;
            this.gate = gate;
            this.windowKind = windowKind;
            this.fromMs = fromMs;
            this.toMs = toMs;
        }
    }

    private final Target target;
    private final String analysisRunId;
    /** The registry's parameter-set updates (compacted metadata topic) so profiles resolve exactly as in streaming. */
    private final List<String> parameterUpdates;
    private final BoundedBundle bundle;
    private transient com.ams.flink.cplm.CplmDynamicsParameterSetSupport.MapLookup lookup;
    /** CHG-306 (H2.5): the health context topic's device intervals (none = fused as before H2). */
    private List<String> healthRecords = new ArrayList<>();
    private transient java.util.Map<String, List<com.ams.flink.cplm.health.HealthInterval>> devices;
    /** CHG-399: the structures cplm-api sent ({@code --structures-b64}; empty = none, the registry's current envelope is read). */
    private com.ams.flink.cplm.structure.StructureTimeline structures;
    private transient ListState<CplmNormalizedSample> buffer;
    private transient ValueState<Boolean> armed;
    private static final ObjectMapper MAPPER = new ObjectMapper();

    public EvidenceReconstruction(Target target, String analysisRunId) {
        this(target, analysisRunId, new ArrayList<>());
    }

    public EvidenceReconstruction(Target target, String analysisRunId, List<String> parameterUpdates) {
        this(target, analysisRunId, parameterUpdates, null);
    }

    /** With the bundle the original run carried (3C.1): the reconstruction evaluates under the same configuration. */
    public EvidenceReconstruction(Target target, String analysisRunId, List<String> parameterUpdates, BoundedBundle bundle) {
        this.bundle = bundle;
        this.target = target;
        this.analysisRunId = analysisRunId == null ? "" : analysisRunId;
        this.parameterUpdates = parameterUpdates == null ? new ArrayList<>() : new ArrayList<>(parameterUpdates);
    }

    public EvidenceReconstruction withHealthRecords(List<String> records) {
        this.healthRecords = records == null ? new ArrayList<>() : new ArrayList<>(records);
        return this;
    }

    /** CHG-399: the run's structure timeline (null / empty = none: the loop's declaration is read from the registry). */
    public EvidenceReconstruction withStructures(com.ams.flink.cplm.structure.StructureTimeline timeline) {
        this.structures = timeline;
        return this;
    }

    /** short | long | fusion; G12 -> IllegalArgumentException("NOT_RECONSTRUCTABLE_EVENT_KEYED"). */
    public static String tierOf(String gate) {
        if (SHORT.contains(gate)) return "short";
        if (LONG.contains(gate)) return "long";
        if (FUSION.contains(gate)) return "fusion";
        if ("G12".equals(gate)) throw new IllegalArgumentException("NOT_RECONSTRUCTABLE_EVENT_KEYED: G12 evidence is owned by the response job");
        throw new IllegalArgumentException("UNKNOWN_GATE: " + gate);
    }

    /** The pure rebuild: the requested gate's tier over [from, to) with the artifacts of that gate only. */
    public static List<EvidenceArtifact> rebuild(List<CplmNormalizedSample> samples, Target t) {
        return rebuild(samples, t, null);
    }

    /** CHG-306: with the loop's health timeline (null = none, as before H2), as the live fusion job had it. */
    public static List<EvidenceArtifact> rebuild(List<CplmNormalizedSample> samples, Target t, com.ams.flink.cplm.health.HealthTimeline health) {
        return rebuild(samples, t, health, null);
    }

    /**
     * CHG-399 (R02 18): with the loop's declared not-supported reasons ({@link SupportScope#reasons}; null = none, exactly as
     * before) - the fused tier marks its checks NOT_SUPPORTED as the live Fusion job does, so a reconstructed G13 / G15 record
     * equals the live one. The short and long tiers are not marked live either (their jobs publish the raw figures).
     */
    public static List<EvidenceArtifact> rebuild(List<CplmNormalizedSample> samples, Target t, com.ams.flink.cplm.health.HealthTimeline health,
                                                 String[] notSupported) {
        String tier = tierOf(t.gate);
        List<EvidenceArtifact> all;
        switch (tier) {
            case "short": {
                CplmShortFeatureResult r = CplmGateEngine.computeShortFeatures(samples, t.fromMs, t.toMs, t.windowKind);
                all = ShortArtifacts.artifacts(r);
                break;
            }
            case "long": {
                CplmLongDiagnosticsResult r = CplmGateEngine.computeLongDiagnostics(samples, t.fromMs, t.toMs, t.windowKind);
                all = LongArtifacts.artifacts(r, 0);
                break;
            }
            default: {
                CplmLongDiagnosticsResult longD = CplmGateEngine.computeLongDiagnostics(samples, t.fromMs, t.toMs, t.windowKind);
                CplmShortFeatureResult shortF = CplmGateEngine.computeShortFeatures(samples, t.fromMs, t.toMs, t.windowKind);
                com.ams.flink.cplm.fusion.HealthLanes lanes = com.ams.flink.cplm.fusion.HealthFusion.choose(health, t.fromMs, t.toMs).applied;
                longD.notSupported = notSupported;
                CplmGateResult fused = health == null ? CplmGateFusionEngine.fuse(shortF, longD)
                        : CplmGateFusionEngine.fuse(shortF, longD, false, false, null, null, lanes);
                SupportScope.apply(fused, notSupported);                       // CHG-399, as FusionStep (a no-op without reasons)
                all = FusionArtifacts.artifacts(fused);
            }
        }
        List<EvidenceArtifact> out = new ArrayList<>();
        for (EvidenceArtifact a : all) {
            if (!t.gate.equals(a.gate)) continue;
            a.provenance.put("purpose", "EVIDENCE_RECONSTRUCTION");
            a.provenance.put("reconstructs", t.methodRunId);
            out.add(a);
        }
        return out;
    }

    @Override
    public void open(Configuration parameters) {
        // the identity of a run includes its bundle hash: the profile must resolve as the streaming job resolved it,
        // i.e. with the registry's parameter set (engineering ranges, overrides) applied, not the bare spine
        lookup = com.ams.flink.cplm.CplmParameterUpdateReader.lookupFrom(parameterUpdates);
        devices = com.ams.flink.cplm.health.HealthHistory.devices(healthRecords);
        buffer = getRuntimeContext().getListState(new ListStateDescriptor<>("reconstruction-buffer", TypeInformation.of(CplmNormalizedSample.class)));
        armed = getRuntimeContext().getState(new ValueStateDescriptor<>("reconstruction-armed", Boolean.class));
    }

    @Override
    public void processElement(CplmNormalizedSample s, Context ctx, Collector<String> out) throws Exception {
        if (s.eventTsMs < target.fromMs || s.eventTsMs >= target.toMs) return;
        buffer.add(s);
        if (armed.value() == null) {
            // BATCH runtime: the timer fires once this key's input is exhausted (watermark -> MAX)
            ctx.timerService().registerEventTimeTimer(target.toMs);
            armed.update(Boolean.TRUE);
        }
    }

    @Override
    public void onTimer(long timestamp, OnTimerContext ctx, Collector<String> out) throws Exception {
        List<CplmNormalizedSample> samples = new ArrayList<>();
        for (CplmNormalizedSample s : buffer.get()) samples.add(s);
        samples.sort((a, b) -> Long.compare(a.eventTsMs, b.eventTsMs));
        buffer.clear();
        if (!samples.isEmpty()) {
            // the profile as the streaming job resolved it (registry attributes), plus the run's bundle when it carried one
            CplmNormalizedSample first = samples.get(0);
            com.ams.flink.cplm.CplmLoopDynamicsProfile profile = com.ams.flink.cplm.CplmDynamicsParameterSetSupport.resolve(first.loopId, first.loopType, first.assetUuid, lookup);
            if (bundle != null) profile = bundle.apply(profile);
            for (CplmNormalizedSample s : samples) s.resolvedProfile = profile;
        }
        long nowMs = System.currentTimeMillis();
        String loopId = samples.isEmpty() ? null : samples.get(0).loopId;
        for (EvidenceArtifact a : rebuild(samples, target, com.ams.flink.cplm.health.HealthHistory.timeline(loopId, lookup, devices),
                notSupported(loopId, samples))) {
            if (!analysisRunId.isEmpty()) a.provenance.put("analysis_run_id", analysisRunId);
            for (String record : EvidenceKafkaRecords.records(a, MAPPER, nowMs)) out.collect(record);
        }
    }

    /**
     * CHG-399: what the loop declared at the support's newest sample (the Long job's rule) - its segment when cplm-api listed it,
     * else the registry's current envelope, as the live profile join stamps it. Only the fused tier reads it.
     */
    private String[] notSupported(String loopId, List<CplmNormalizedSample> samples) {
        if (loopId == null || samples.isEmpty() || !"fusion".equals(tierOf(target.gate))) return null;
        boolean listed = structures != null && structures.lists(loopId);
        long newest = samples.get(samples.size() - 1).eventTsMs;
        return SupportScope.reasons(listed ? structures.at(loopId, newest, lookup) : null, listed, loopId, lookup);
    }
}
