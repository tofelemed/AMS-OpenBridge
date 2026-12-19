package com.ams.flink.cplm;

import com.ams.flink.cplm.engine.LongDiagnosticsCalculator;
import com.ams.flink.cplm.structure.PairEvaluator;
import com.ams.flink.cplm.structure.PairHealthInput;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * CHG-232: the Long job's calculation for one 15-minute mark - the 4 h / 12 h / 24 h slices {@code [mark - W, mark)} of
 * the loop's memory, each with its aligned short slice and the coverage stamp (CHG-226) - as one pure function, so the
 * live job ({@code CplmLongDiagnosticsStreamJob.LongDiagnosticsProcessFunction.onTimer}) and the bounded recalculation
 * job run exactly the same code. State, eviction, de-duplication, evidence and timers stay with the caller.
 */
public final class LongMarkCalculator {

    /** A slice with fewer samples is not emitted at all - the usual reason a sparse loop never produces a verdict. */
    static final int MIN_SAMPLES = 32;
    static final long WINDOW_4H_MS = 4L * 60L * 60L * 1000L;
    static final long WINDOW_12H_MS = 12L * 60L * 60L * 1000L;
    static final long WINDOW_24H_MS = 24L * 60L * 60L * 1000L;
    /** The slices in emission order (fusion reads only 12h / 24h by default). */
    private static final String[] KINDS = {"4h", "12h", "24h"};
    private static final long[] LENGTHS_MS = {WINDOW_4H_MS, WINDOW_12H_MS, WINDOW_24H_MS};

    private LongMarkCalculator() {
    }

    /**
     * The results for the mark at {@code markTs}, in slice order 4h, 12h, 24h; a slice below {@link #MIN_SAMPLES} is
     * left out. The results keep their transient intermediates, so the caller can build the evidence from them.
     *
     * @param loopId         the loop (the job's key); each result takes its loop id from its slice's samples, as the
     *                       live job always did
     * @param ownSorted      the loop's own samples, already evicted and with each timestamp once. A bounded run passes
     *                       them in time order; the live job passes its buffer in arrival order. The engine sorts each
     *                       slice for the numbers, but the order passed still decides the metadata: the last sample's
     *                       configured peer list and relationship revision (G13), and inside the engine the result's
     *                       loop id ({@code rawSamples.get(0)}) and its loop type, asset and site
     *                       ({@code SignalMath.firstNonBlank} in the order passed). It matters only when samples of one
     *                       window carry different metadata (CHG-232: the bounded job stamps the same on all of them)
     * @param peersSorted    the peers' copies fanned out to this loop (same horizon, each (peer, timestamp) once); null
     *                       or empty = no peer samples
     * @param markTs         the mark (window end, exclusive)
     * @param profile        the dynamics profile to apply; null = the one the newest sample carries, else the loop
     *                       type's default (the live job passes null)
     * @param coverageFromMs from when the memory covers (CHG-226); null = unknown, nothing stamped
     */
    public static List<CplmLongDiagnosticsResult> compute(String loopId, List<CplmNormalizedSample> ownSorted,
                                                          List<CplmNormalizedSample> peersSorted, long markTs,
                                                          CplmLoopDynamicsProfile profile, Long coverageFromMs) {
        List<CplmNormalizedSample> own = ownSorted == null ? Collections.emptyList() : ownSorted;
        // v2.5 (2F.1): the peers' samples grouped by peer; the configured peer list is the one the newest own
        // sample carried from the registry broadcast
        Map<String, List<CplmNormalizedSample>> peersById = new HashMap<>();
        if (peersSorted != null) {
            for (CplmNormalizedSample s : peersSorted) peersById.computeIfAbsent(s.loopId, k -> new ArrayList<>()).add(s);
        }
        CplmNormalizedSample newest = own.isEmpty() ? null : own.get(own.size() - 1);
        LongDiagnosticsCalculator.PeerContext peers = new LongDiagnosticsCalculator.PeerContext(
                newest == null ? null : newest.configuredPeers, peersById, newest == null ? 0 : newest.relationshipRevision);

        List<CplmLongDiagnosticsResult> results = new ArrayList<>(KINDS.length);
        for (int k = 0; k < KINDS.length; k++) {
            long cutoff = markTs - LENGTHS_MS[k];
            List<CplmNormalizedSample> slice = new ArrayList<>();
            for (CplmNormalizedSample s : own) {
                if (s.eventTsMs >= cutoff && s.eventTsMs < markTs) slice.add(s);
            }
            if (slice.size() < MIN_SAMPLES) continue;
            CplmLongDiagnosticsResult r = CplmGateEngine.computeLongDiagnostics(slice, cutoff, markTs, KINDS[k], profile, peers);
            r.alignedShort = CplmGateEngine.computeShortFeatures(slice, cutoff, markTs, KINDS[k], profile);
            // CHG-264..CHG-270 (loop types Phase 2): the cascade pair window from the loop's own and its partner's samples;
            // null - nothing added to the result - for every loop that is not the master or slave of a confirmed cascade
            r.cascade = PairEvaluator.evaluate(r.loopId, newest == null ? null : newest.loopStructure, slice, peersById,
                    cutoff, markTs, KINDS[k], profile, PairHealthInput.NONE);
            // CHG-360..363 (loop types Phase 5): ratio / split range / override / feedforward; null for every other loop
            r.structure = com.ams.flink.cplm.structure.TypeEvaluator.evaluate(r.loopId, newest == null ? null : newest.loopStructure,
                    slice, peersById, cutoff, markTs, profile);
            // CHG-415 (R02 13 / 18): what the loop declares this release does not calculate; null for every other loop
            r.notSupported = com.ams.flink.cplm.structure.SupportScope.reasons(newest == null ? null : newest.loopStructure);
            LongBufferCoverage.stamp(r, coverageFromMs);
            results.add(r);
        }
        return results;
    }
}
