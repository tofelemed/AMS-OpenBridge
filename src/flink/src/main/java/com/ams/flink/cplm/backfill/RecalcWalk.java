package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmGateResult;
import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.CplmParameterSetBroadcastSupport;
import com.ams.flink.cplm.FusionStep;
import com.ams.flink.cplm.LongMarkCalculator;
import com.ams.flink.cplm.condition.ConditionDetector;
import com.ams.flink.cplm.condition.ConditionEvent;
import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.replay.IotDbBoundedSource;

import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Function;
import java.util.function.Supplier;

/**
 * CHG-232 (Task 3.2): one loop's recalculation, mark by mark, with the live jobs' own code - what the live path would
 * have produced had the samples been there in time:
 * <ul>
 *   <li>the memory is the live Long job's: valid samples only (the ingest filter), in time order, each timestamp once
 *       (first kept, CHG-062a), evicted at mark - 24 h 10 min; the peers' copies the same per (peer, timestamp). Samples
 *       are used as read: nothing is held across a hole (no materialisation);</li>
 *   <li>each mark from read-from + 24 h to the last mark: {@link LongMarkCalculator#compute} (the live timer's code);
 *       every result of a fused kind crosses the long topic as JSON, takes the fusion job's profile and the registry's
 *       evidence flags (LongProfileBroadcastFn), and goes through {@link FusionStep#apply} with the conditions open before
 *       the mark ({@link ConditionDetector} replayed in order, kept kind -> latest event as the fusion job keeps them) and
 *       no health lanes; the family history carries forward per window kind;</li>
 *   <li>the listener sees every fused verdict with the long result it came from, and whether it is to be emitted
 *       (from the first mark, a target); CHG-235: and every event of the condition replay, as the live Condition job
 *       would have sent it.</li>
 * </ul>
 * Each sample also gets what the live tuples and the live path stamp on it: the loop's site and asset id, the grid
 * ingestion declares (the historian stores neither), and the registry's configured peers.
 */
public final class RecalcWalk {
    /** The Long job's memory horizon behind a mark (CplmLongDiagnosticsStreamJob.BUFFER_RETENTION_MS). */
    static final long RETENTION_MS = (24L * 60L + 10L) * 60_000L;

    private RecalcWalk() {
    }

    /**
     * Every fused verdict in mark order; {@code priorFamilies} is the history it was fused against (never null).
     * CHG-232 (3.2b): {@code longResult} is the window's long result as {@link LongMarkCalculator#compute} returned it -
     * with its transient intermediates, which the Long tier's evidence is built from (the verdict was fused from its
     * long-topic copy, as live). Final review C-I3: {@code historianQualityAssumed} - the window holds a sample (own or
     * a peer's copy) whose quality the historian did not store, taken as GOOD by assumption ({@link #qualityAssumed}).
     */
    public interface Listener {
        void step(long markMs, String windowKind, List<String> priorFamilies, CplmLongDiagnosticsResult longResult,
                  CplmGateResult result, boolean emitted, boolean historianQualityAssumed) throws Exception;

        /**
         * CHG-235 (Task 4.3 Part A): every event of the condition replay (OPEN, UPDATE, CLOSED) as the live detector gives
         * it, in sample order; {@code firstSampleMs}: the loop's first replayed sample (a condition starting there began
         * before the read).
         */
        default void condition(ConditionEvent event, long firstSampleMs) throws Exception {
        }
    }

    /** CHG-344: a loop's structure at an instant ({@link com.ams.flink.cplm.structure.StructureTimeline#at}). */
    public interface StructureAt {
        CplmLoopStructure at(String loopId, long tMs);
    }

    /** One loop's samples and context, as read. */
    public static final class Inputs {
        final String loopId;
        final List<CplmNormalizedSample> own;
        final Map<String, List<CplmNormalizedSample>> peers;
        final List<String> configuredPeers;
        final long relationshipRevision;
        final String site;
        final String assetUuid;
        final int gridSeconds;
        final Supplier<CplmLoopDynamicsProfile> profile;
        final String loopEvidenceJson;
        /** CHG-261: loop -> its structure, as the live profile join stamps it on every sample (none by default). */
        Function<String, CplmLoopStructure> loopStructures = id -> null;

        /**
         * @param peers           configured peer -> its samples (absent or empty = the peer has no data: no copies, as live)
         * @param assetUuid       the registry's asset id the live tuples carry (asset_uuid); null = none
         * @param gridSeconds     the declared grid; 0 = estimated from the samples ({@link #estimateGridSeconds})
         * @param profile         a fresh resolution per call (each live job resolves its own)
         * @param loopEvidenceJson the registry's {@code <loop>:cplm.loop.evidence} value; null = none
         */
        public Inputs(String loopId, List<CplmNormalizedSample> own, Map<String, List<CplmNormalizedSample>> peers,
                      List<String> configuredPeers, long relationshipRevision, String site, String assetUuid, int gridSeconds,
                      Supplier<CplmLoopDynamicsProfile> profile, String loopEvidenceJson) {
            this.loopId = loopId;
            this.own = own == null ? Collections.emptyList() : own;
            this.peers = peers == null ? Collections.emptyMap() : peers;
            this.configuredPeers = configuredPeers == null ? Collections.emptyList() : configuredPeers;
            this.relationshipRevision = relationshipRevision;
            this.site = site;
            this.assetUuid = assetUuid;
            this.gridSeconds = gridSeconds;
            this.profile = profile;
            this.loopEvidenceJson = loopEvidenceJson;
        }

        /** CHG-306 (H2.5): the loop's health timeline (null = no H2 binding: fused as before H2). */
        com.ams.flink.cplm.health.HealthTimeline health;

        /** CHG-306: the health the live fusion job would have had (switch and lanes as at each window end). */
        public Inputs withHealth(com.ams.flink.cplm.health.HealthTimeline health) {
            this.health = health;
            return this;
        }

        /** CHG-344 (Phase 4, 4.3): a loop's structure at an instant; null = the per-loop function above (as before). */
        StructureAt structureAt;
        /** CHG-344: the cascade partners outside the configured peers -> their samples (stamped like live tuples). */
        Map<String, List<CplmNormalizedSample>> partners = Collections.emptyMap();

        /**
         * CHG-344: the structure valid at each sample's time (own, peers' and partners' copies, as the live join stamped it
         * then) and the partners' samples - each copied to this loop only while its structure names that partner, as the
         * live fan-out copies them (CHG-271). With neither, the walk is exactly the one before Phase 4.
         */
        public Inputs withPartners(StructureAt at, Map<String, List<CplmNormalizedSample>> partners) {
            this.structureAt = at;
            this.partners = partners == null ? Collections.emptyMap() : partners;
            return this;
        }

        /** CHG-261: the structures to stamp (carried only, as live; nothing in the walk reads them). */
        public Inputs withLoopStructures(Function<String, CplmLoopStructure> structures) {
            this.loopStructures = structures == null ? id -> null : structures;
            return this;
        }
    }

    /**
     * Walks the marks; returns the loop's samples as replayed (valid, time order, each timestamp once, stamped) - the
     * series the System Response replay runs over afterwards (CHG-235).
     */
    public static List<CplmNormalizedSample> run(RecalcPlan plan, Inputs in, Listener listener) throws Exception {
        List<CplmNormalizedSample> own = memory(in.own, in.gridSeconds);
        long firstSampleMs = own.isEmpty() ? Long.MIN_VALUE : own.get(0).eventTsMs;
        CplmLoopStructure ownStructure = in.loopStructures.apply(in.loopId);
        for (CplmNormalizedSample s : own) {
            if (s.site == null || s.site.trim().isEmpty()) s.site = in.site;
            if (s.assetUuid == null || s.assetUuid.trim().isEmpty()) s.assetUuid = in.assetUuid;   // the tuple's asset_uuid
            s.peerOfLoopId = null;
            s.configuredPeers = in.configuredPeers;                     // the peer fan-out stamps the registry's list
            s.relationshipRevision = in.relationshipRevision;
            s.loopStructure = in.structureAt == null ? ownStructure     // CHG-261: the live profile join stamps it
                    : in.structureAt.at(in.loopId, s.eventTsMs);         // CHG-344: the one valid at the sample's time
        }
        List<List<CplmNormalizedSample>> peers = new ArrayList<>();
        for (String peer : in.configuredPeers) {
            List<CplmNormalizedSample> copies = new ArrayList<>();
            CplmLoopStructure peerStructure = in.loopStructures.apply(peer);
            for (CplmNormalizedSample s : memory(in.peers.get(peer), 0)) {
                CplmNormalizedSample c = s.peerCopy(in.loopId);
                c.loopStructure = in.structureAt == null ? peerStructure // live: a peer copy carries the peer's structure
                        : in.structureAt.at(peer, c.eventTsMs);
                copies.add(c);
            }
            if (!copies.isEmpty()) peers.add(copies);
        }
        List<CplmNormalizedSample> partnerCopies = partnerCopies(in);      // CHG-344
        if (!partnerCopies.isEmpty()) peers.add(partnerCopies);
        // each live job resolves its own profile: the Long job's samples, the Condition job's, the fusion job's at the window end
        CplmLoopDynamicsProfile longProfile = in.profile.get();
        CplmLoopDynamicsProfile conditionProfile = in.profile.get();
        CplmLoopDynamicsProfile fusionProfile = in.profile.get();

        ConditionDetector detector = new ConditionDetector();
        Map<String, ConditionEvent> open = new HashMap<>();
        Map<String, List<String>> history = new HashMap<>();
        int conditionAt = 0, lo = 0, hi = 0;
        int[] peerLo = new int[peers.size()], peerHi = new int[peers.size()];
        // final review C-I3: assumed-quality counts, so each window asks in O(log n)
        int[] ownAssumed = assumedPrefix(own);
        List<int[]> peerAssumed = new ArrayList<>();
        for (List<CplmNormalizedSample> p : peers) peerAssumed.add(assumedPrefix(p));
        // CHG-421: the memory covers from the read start or, when the historian has nothing before it, from the first sample - as
        // live after a fresh start (the longer persistence warm-up read starts before many loops' data)
        long coverageFrom = own.isEmpty() ? plan.readFromMs : Math.max(plan.readFromMs, firstSampleMs);
        for (long mark = plan.walkStartMs(); mark <= plan.lastMarkMs; mark += RecalcPlan.MARK_MS) {
            while (conditionAt < own.size() && own.get(conditionAt).eventTsMs < mark) {
                for (ConditionEvent e : detector.onSample(own.get(conditionAt), conditionProfile)) {
                    if ("CLOSED".equals(e.state)) open.remove(e.kind); else open.put(e.kind, e);
                    listener.condition(e, firstSampleMs);
                }
                conditionAt++;
            }
            long horizon = mark - RETENTION_MS;
            while (lo < own.size() && own.get(lo).eventTsMs < horizon) lo++;
            while (hi < own.size() && own.get(hi).eventTsMs < mark) hi++;
            List<CplmNormalizedSample> peerMemory = new ArrayList<>();
            for (int i = 0; i < peers.size(); i++) {
                List<CplmNormalizedSample> p = peers.get(i);
                while (peerLo[i] < p.size() && p.get(peerLo[i]).eventTsMs < horizon) peerLo[i]++;
                while (peerHi[i] < p.size() && p.get(peerHi[i]).eventTsMs < mark) peerHi[i]++;
                peerMemory.addAll(p.subList(peerLo[i], Math.max(peerLo[i], peerHi[i])));
            }
            List<CplmNormalizedSample> ownMemory = own.subList(lo, Math.max(lo, hi));
            for (CplmLongDiagnosticsResult r : LongMarkCalculator.compute(in.loopId, ownMemory, peerMemory, mark, longProfile, coverageFrom)) {
                if (!plan.fuseKinds.contains(r.windowKind)) continue;  // the fusion job fuses its configured kinds only
                CplmLongDiagnosticsResult longD = CplmLongDiagnosticsResult.fromJson(r.toJson());   // the long topic
                if (longD == null || longD.loopId == null || longD.loopId.isEmpty()) continue;
                longD.resolvedProfile = fusionProfile;
                CplmParameterSetBroadcastSupport.applyLoopEvidenceJson(longD, in.loopEvidenceJson);
                List<String> prior = history.get(longD.windowKind);
                // CHG-306 (H2.5): the health the live job used for this window (none, or the old reading, before H2)
                HealthLanes lanes = com.ams.flink.cplm.fusion.HealthFusion.choose(in.health, longD.windowStartMs, longD.windowEndMs).applied;
                FusionStep.Outcome step = FusionStep.apply(longD, prior, OpenConditions.of(new HashMap<>(open)),
                        lanes, FusionStep.profileFor(longD));
                history.put(longD.windowKind, step.nextFamilies());
                boolean assumed = assumedIn(own, ownAssumed, r.windowStartMs, hi);
                for (int i = 0; i < peers.size() && !assumed; i++) assumed = assumedIn(peers.get(i), peerAssumed.get(i), r.windowStartMs, peerHi[i]);
                listener.step(mark, longD.windowKind, prior == null ? Collections.emptyList() : prior, r, step.result(),
                        plan.emits(in.loopId, longD.windowKind, mark), assumed);
            }
        }
        return own;
    }

    /**
     * CHG-344 (Phase 4, item 4.3): the cascade partners' copies this loop's key would have held live - a partner sample at
     * t is copied while the loop's structure at t names that partner (the live fan-out's routing, CHG-271), carrying the
     * partner's own structure at t. Valid samples, time order, each (partner, timestamp) once; a partner that is also a
     * configured peer is already copied as a peer (live sends one copy).
     */
    static List<CplmNormalizedSample> partnerCopies(Inputs in) {
        List<CplmNormalizedSample> out = new ArrayList<>();
        if (in.structureAt == null || in.partners.isEmpty()) return out;
        for (Map.Entry<String, List<CplmNormalizedSample>> e : in.partners.entrySet()) {
            String partner = e.getKey();
            if (in.configuredPeers.contains(partner)) continue;
            for (CplmNormalizedSample s : memory(e.getValue(), 0)) {
                CplmLoopStructure mine = in.structureAt.at(in.loopId, s.eventTsMs);
                String named = com.ams.flink.cplm.structure.PairEvaluator.partnerOf(
                        com.ams.flink.cplm.structure.PairEvaluator.cascadeMembership(mine));
                if (!partner.equals(named)) continue;
                CplmNormalizedSample c = s.peerCopy(in.loopId);
                c.loopStructure = in.structureAt.at(partner, s.eventTsMs);
                out.add(c);
            }
        }
        out.sort(Comparator.comparingLong(x -> x.eventTsMs));
        return out;
    }

    /**
     * Final review C-I3: whether a sample's quality is an assumption - a historian row without a stored quality (written
     * before the quality measurement existed), read as GOOD. The replay job's own test for its HISTORIAN_QUALITY_ASSUMED
     * flag ({@link IotDbBoundedSource#qualityAssumed}).
     */
    static boolean qualityAssumed(CplmNormalizedSample s) {
        return IotDbBoundedSource.qualityAssumed(Collections.singletonList(s));
    }

    /** {@code out[i]}: how many of {@code sorted}'s first i samples have an assumed quality. */
    static int[] assumedPrefix(List<CplmNormalizedSample> sorted) {
        int[] out = new int[sorted.size() + 1];
        for (int i = 0; i < sorted.size(); i++) out[i + 1] = out[i] + (qualityAssumed(sorted.get(i)) ? 1 : 0);
        return out;
    }

    /** Whether a sample of {@code sorted} in [fromMs, the sample at index {@code endExclusive}) has an assumed quality. */
    static boolean assumedIn(List<CplmNormalizedSample> sorted, int[] prefix, long fromMs, int endExclusive) {
        int a = 0, b = endExclusive;                                    // the first index at or after fromMs
        while (a < b) {
            int m = (a + b) >>> 1;
            if (sorted.get(m).eventTsMs < fromMs) a = m + 1; else b = m;
        }
        return endExclusive > a && prefix[endExclusive] - prefix[a] > 0;
    }

    /** Valid samples in time order, each timestamp once (the first read), with the declared grid stamped where missing. */
    static List<CplmNormalizedSample> memory(List<CplmNormalizedSample> read, int declaredGridSeconds) {
        List<CplmNormalizedSample> sorted = new ArrayList<>();
        if (read == null) return sorted;
        for (CplmNormalizedSample s : read) if (s != null && s.isValid) sorted.add(s);
        sorted.sort(Comparator.comparingLong(s -> s.eventTsMs));                  // stable: the first read stays first
        List<CplmNormalizedSample> out = new ArrayList<>(sorted.size());
        Set<Long> seen = new HashSet<>();
        for (CplmNormalizedSample s : sorted) if (seen.add(s.eventTsMs)) out.add(s);
        int grid = declaredGridSeconds > 0 ? declaredGridSeconds : estimateGridSeconds(out);
        if (grid > 0) for (CplmNormalizedSample s : out) if (s.gridSeconds <= 0) s.gridSeconds = grid;
        return out;
    }

    /**
     * The grid the live tuples declare ({@code grid_seconds}, which G0's expected count uses), estimated from the
     * stored timestamps (fix round 1, ruling: a median, rounded to whole seconds, at least 1 s). The median is taken over
     * two-interval spans, half of {@code t[i+2] - t[i]}: on a clean grid and with scattered drops that is the median
     * interval (a drop lengthens a minority of spans, so the median does not move - the old guarded mean did), and it
     * also holds on the plant's whole-second stamps around its grid (4 s / 6 s on 5 s, Marun 2026-09-27), where a
     * single-interval median says 4 s or 6 s, never 5 s. {@code sorted}: time order, each timestamp once. 0 = fewer than
     * three samples (no estimate; the engine infers the period per window).
     */
    static int estimateGridSeconds(List<CplmNormalizedSample> sorted) {
        if (sorted.size() < 3) return 0;
        List<Long> spans = new ArrayList<>(sorted.size() - 2);
        for (int i = 2; i < sorted.size(); i++) spans.add(sorted.get(i).eventTsMs - sorted.get(i - 2).eventTsMs);
        Collections.sort(spans);
        long medianSpan = spans.get(spans.size() / 2);
        return (int) Math.max(1, Math.round(medianSpan / 2000.0));
    }
}
