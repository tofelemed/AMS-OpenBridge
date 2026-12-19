package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.engine.SignalMath;

import java.util.Collections;
import java.util.List;
import java.util.Map;

/**
 * CHG-264..CHG-270 (loop types Phase 2): the Long job's entry point for one cascade window. Called by
 * LongMarkCalculator for each 4 h / 12 h / 24 h slice of a loop whose newest sample says it is the MASTER or the SLAVE of
 * a confirmed cascade; returns null for every other loop, so a standalone loop's result is never touched.
 *
 * The partner's samples are the copies the peer fan-out delivers to this loop's key (CHG-271 adds structure partners to
 * the fan-out next to the G13 peers); no new keying, state or operator.
 */
public final class PairEvaluator {

    private PairEvaluator() {
    }

    /** The cascade membership of a structure in which the loop is MASTER or SLAVE with a partner of the other role. */
    public static CplmLoopStructure.Membership cascadeMembership(CplmLoopStructure structure) {
        if (structure == null || structure.memberships == null) return null;
        for (CplmLoopStructure.Membership m : structure.memberships) {
            if (m == null || !"CASCADE".equals(m.kind) || !RoleApplicability.engineApplies(m.kind, m.role)) continue;
            if (partnerOf(m) != null) return m;
        }
        return null;
    }

    /** The partner of the other cascade role (MASTER for a SLAVE, SLAVE for a MASTER); null when the structure has none. */
    public static String partnerOf(CplmLoopStructure.Membership m) {
        if (m == null || m.partners == null) return null;
        String want = "MASTER".equals(m.role) ? "SLAVE" : "MASTER";
        for (CplmLoopStructure.Partner p : m.partners) {
            if (p != null && want.equals(p.role) && p.loopId != null && !p.loopId.isEmpty()) return p.loopId;
        }
        return null;
    }

    /**
     * The window's pair assessment, or null when the loop is in no cascade.
     *
     * @param own        the loop's own samples (any order; filtered to the window here)
     * @param peersById  the fanned-out copies by loop id (the partner's are among them)
     * @param ownProfile the loop's own profile (only for its masked control error band)
     */
    public static PairAssessment evaluate(String loopId, CplmLoopStructure structure, List<CplmNormalizedSample> own,
                                          Map<String, List<CplmNormalizedSample>> peersById, long start, long end, String kind,
                                          CplmLoopDynamicsProfile ownProfile, PairHealthInput health) {
        CplmLoopStructure.Membership m = cascadeMembership(structure);
        if (m == null || loopId == null) return null;
        String partner = partnerOf(m);
        boolean isMaster = "MASTER".equals(m.role);
        List<CplmNormalizedSample> partnerSamples = peersById == null ? null : peersById.get(partner);
        if (partnerSamples == null) partnerSamples = Collections.emptyList();
        List<CplmNormalizedSample> masterIn = isMaster ? own : partnerSamples;
        List<CplmNormalizedSample> slaveIn = isMaster ? partnerSamples : own;

        PairMeasures.Scale sc = scale(m);
        PairTimeline t = PairTimeline.of(slaveIn, masterIn, start, end, sc.slaveSpan());
        PairAssessment a = new PairAssessment();
        a.structureId = m.structureId;
        a.role = m.role;
        a.partnerLoopId = partner;
        a.masterLoopId = isMaster ? loopId : partner;
        a.slaveLoopId = isMaster ? partner : loopId;
        CplmLoopDynamicsProfile md = classDefault(a.masterLoopId, t.master);
        CplmLoopDynamicsProfile sd = classDefault(a.slaveLoopId, t.slave);
        PairMeasures.measure(a, t, sc, md, sd, start, end, kind);
        if (t.size() == 0) a.unknownShare = 1.0;                  // no slave samples in reach: the state is unknown
        PairStateSegments.fill(a, t);                             // CHG-348: the state as runs (Replay, Window Inspector)
        CauseRules.decide(a, health, start, end, () -> PairMeasures.slaveShape(a, t, sd, start, end, kind));
        own(a, t, isMaster, own, start, end, ownProfile);
        return a;
    }

    /** This loop's view: the share it is judged, why not, and (a master) its control error while closed (item 2.4). */
    static void own(PairAssessment a, PairTimeline t, boolean isMaster, List<CplmNormalizedSample> ownIn, long start, long end,
                    CplmLoopDynamicsProfile profile) {
        if (t.size() == 0) {
            a.ownJudgedShare = 1.0;
            return;
        }
        a.ownJudgedShare = t.judgedShare(isMaster);
        if (a.ownJudgedShare < RoleDefaults.ROLE_JUDGED_MIN_SHARE) {
            CascadeState dom = t.dominantNotJudged(isMaster);
            CascadeState.Exclusion e = dom == null ? null : dom.exclusion(isMaster);
            a.ownExclusion = e == null ? null : e.name();
        }
        if (!isMaster) return;
        List<CplmNormalizedSample> mine = PairTimeline.window(ownIn, start, end);
        // the profile the short calculation used: the one passed, else the newest carried one, else the class default
        CplmLoopDynamicsProfile p = profile != null ? profile : SignalMath.latestResolvedProfile(mine, mine);
        if (p == null) p = classDefault(a.masterLoopId, mine);
        double band = p.goodErrorBand();
        int n = 0, good = 0;
        double abs = 0;
        for (CplmNormalizedSample s : mine) {
            if (t.stateAt(s.eventTsMs) != CascadeState.CLOSED) continue;
            double e = Math.abs(s.sp - s.pv);
            n++;
            abs += e;
            if (e <= band) good++;
        }
        a.ownMaskedSamples = n;
        if (n > 0) {
            a.ownMaskedGoodErrorPct = (double) good / n;
            a.ownMaskedMae = abs / n;
        }
    }

    static PairMeasures.Scale scale(CplmLoopStructure.Membership m) {
        PairMeasures.Scale s = new PairMeasures.Scale();
        if (m.slaveSpLow != null && m.slaveSpHigh != null) {
            s.slaveSpLow = m.slaveSpLow;
            s.slaveSpHigh = m.slaveSpHigh;
        }
        if (m.masterOpLow != null && m.masterOpHigh != null && m.masterOpHigh > m.masterOpLow) {
            s.masterOpLow = m.masterOpLow;
            s.masterOpHigh = m.masterOpHigh;
        }
        s.modelSpeedRatio = m.speedRatio;                          // CHG-294: the model-based ratio, when cplm-api sent one
        s.modelSpeedRatioState = m.speedRatioState;
        s.modelSpeedRatioReason = m.speedRatioReason;
        s.modelInnerState = m.speedRatioInnerModelState;          // R02 M1 (CHG-394)
        s.modelOuterState = m.speedRatioOuterModelState;
        s.linkBias = m.linkBias;                                   // R02 L2 (CHG-398)
        s.linkRateLimit = m.linkRateLimit;
        if (m.slaveOpLow != null && m.slaveOpHigh != null && m.slaveOpHigh > m.slaveOpLow) {
            s.slaveOpLow = m.slaveOpLow;
            s.slaveOpHigh = m.slaveOpHigh;
        }
        return s;
    }

    /** The loop's class-default profile from what its samples carry (the same on both sides of the pair). */
    static CplmLoopDynamicsProfile classDefault(String loopId, List<CplmNormalizedSample> samples) {
        String type = null, asset = null;
        for (CplmNormalizedSample s : samples) {
            if (type == null && s.loopType != null && !s.loopType.trim().isEmpty()) type = s.loopType;
            if (asset == null && s.assetUuid != null && !s.assetUuid.trim().isEmpty()) asset = s.assetUuid;
        }
        return CplmDynamicsParameterSetSupport.resolveDefault(loopId, type, asset);
    }
}
