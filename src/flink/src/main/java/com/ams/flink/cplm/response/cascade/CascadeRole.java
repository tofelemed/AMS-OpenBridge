package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.structure.PairEvaluator;

/**
 * CHG-290 (loop types Phase 3, item 3.1 / 3.3): a sample's place in a confirmed cascade, for the System Response job - the
 * same membership rule the Long job's pair evaluation uses ({@link PairEvaluator#cascadeMembership}: a CASCADE MASTER or
 * SLAVE with a partner of the other role). Null for every other loop, so a standalone loop never reaches the cascade code.
 * Not state: resolved again from every sample's {@code loopStructure}.
 */
public final class CascadeRole {
    public final String structureId;
    /** MASTER or SLAVE. */
    public final String role;
    public final String partnerLoopId;

    private CascadeRole(String structureId, String role, String partnerLoopId) {
        this.structureId = structureId == null ? "" : structureId;
        this.role = role;
        this.partnerLoopId = partnerLoopId;
    }

    /** The cascade role of the sample's own loop; null when it is in no confirmed cascade with a partner. */
    public static CascadeRole of(CplmNormalizedSample s) {
        if (s == null) return null;
        return of(s.loopStructure);
    }

    public static CascadeRole of(CplmLoopStructure structure) {
        CplmLoopStructure.Membership m = PairEvaluator.cascadeMembership(structure);
        if (m == null) return null;
        String partner = PairEvaluator.partnerOf(m);
        return partner == null ? null : new CascadeRole(m.structureId, m.role, partner);
    }

    public boolean master() {
        return "MASTER".equals(role);
    }

    /** INNER for the slave (its own output to its PV), OUTER for the master (the slave SP to its PV). */
    public String model() {
        return master() ? "OUTER" : "INNER";
    }

    /** What identifies the role for an open event: a change of any part censors the event (CONTEXT_CHANGED). */
    public String signature() {
        return structureId + "|" + role + "|" + partnerLoopId;
    }
}
