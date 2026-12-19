package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * CHG-347 (loop types Phase 4, item 4.4): what a single-window bounded evaluation (on-demand evaluation for the Window
 * Inspector, the historical replay / rebuild) needs to judge a cascade member as the live engine does - the structure
 * valid at each instant ({@link StructureTimeline}) and the partner's historian samples of the window.
 *
 * {@link #stamp} puts the structure on the window's samples (normal mode and role read it), {@link #evaluate} builds the
 * pair record from the loop's samples and the partner's copies the live fan-out would have routed to it (a partner sample
 * counts while the loop's structure at its time names that partner, CHG-271). Without a context (null) the bounded paths
 * stay exactly as before Phase 4.
 */
public final class PairContext {
    private final StructureTimeline timeline;
    private final CplmDynamicsParameterSetSupport.Lookup lookup;
    private final Map<String, List<CplmNormalizedSample>> partners;

    /** {@code partners}: partner loop -> its historian samples of the window (any order). */
    public PairContext(StructureTimeline timeline, CplmDynamicsParameterSetSupport.Lookup lookup,
                       Map<String, List<CplmNormalizedSample>> partners) {
        this.timeline = timeline == null ? StructureTimeline.EMPTY : timeline;
        this.lookup = lookup;
        this.partners = partners == null ? Collections.emptyMap() : partners;
    }

    public CplmLoopStructure at(String loopId, long tMs) {
        return timeline.at(loopId, tMs, lookup);
    }

    /** Each sample gets the structure its loop had at its time (as the live profile join stamped it). */
    public void stamp(String loopId, List<CplmNormalizedSample> samples) {
        for (CplmNormalizedSample s : samples) s.loopStructure = at(loopId, s.eventTsMs);
    }

    /** The partner copies by partner loop id, as the fan-out would have delivered them to {@code loopId}. */
    public Map<String, List<CplmNormalizedSample>> copiesFor(String loopId) {
        Map<String, List<CplmNormalizedSample>> out = new HashMap<>();
        for (Map.Entry<String, List<CplmNormalizedSample>> e : partners.entrySet()) {
            List<CplmNormalizedSample> l = new ArrayList<>();
            for (CplmNormalizedSample s : e.getValue()) {
                if (s == null || !s.isValid) continue;
                String named = PairEvaluator.partnerOf(PairEvaluator.cascadeMembership(at(loopId, s.eventTsMs)));
                if (!e.getKey().equals(named)) continue;
                CplmNormalizedSample c = s.peerCopy(loopId);
                c.loopStructure = at(e.getKey(), s.eventTsMs);
                l.add(c);
            }
            if (!l.isEmpty()) out.put(e.getKey(), l);
        }
        return out;
    }

    /**
     * The window's pair record (null for a loop in no cascade at the window's newest sample), from the stamped own
     * samples - the Long job's rule: the newest own sample's structure decides the role.
     */
    public PairAssessment evaluate(String loopId, List<CplmNormalizedSample> own, long start, long end, String kind,
                                   CplmLoopDynamicsProfile profile) {
        CplmLoopStructure newest = own.isEmpty() ? null : own.get(own.size() - 1).loopStructure;
        return PairEvaluator.evaluate(loopId, newest, own, copiesFor(loopId), start, end, kind, profile, PairHealthInput.NONE);
    }
}
