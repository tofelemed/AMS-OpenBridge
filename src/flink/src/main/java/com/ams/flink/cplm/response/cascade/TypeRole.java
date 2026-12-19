package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.structure.SplitRangeRules;
import com.ams.flink.cplm.structure.TypeEvaluator;

/**
 * CHG-365 (loop types Phase 5, item 5.6 - "Phase 3 extended to these types"): a sample's place in a confirmed ratio, split
 * range, override or feedforward structure, for the System Response job - the membership the Long job judges
 * ({@link TypeEvaluator#membership}: RATIO/RATIO_SLAVE, SPLIT_RANGE/MASTER, OVERRIDE/CANDIDATE, FEEDFORWARD/SLAVE).
 *
 * A loop that is also a cascade member ({@link CascadeRole#of} not null, e.g. a cascade slave that is also a split-range
 * controller) keeps the cascade path in this release: null here. Null for every other loop, so a standalone loop never
 * reaches the type code. Not state: resolved again from every sample's {@code loopStructure}.
 */
public final class TypeRole {
    public static final String RATIO = "RATIO", SPLIT_RANGE = "SPLIT_RANGE", OVERRIDE = "OVERRIDE", FEEDFORWARD = "FEEDFORWARD";

    public final String structureId, kind, role;
    public final CplmLoopStructure.Membership membership;
    /** Split range only: both valves' split points are set (SplitRangeRules.geometry); false for the other kinds. */
    public final boolean splitPoints;
    /** R02 (CHG-404): a split range declared with more than two valves (not modelled per side). */
    public final boolean moreThanTwoValves;

    private TypeRole(CplmLoopStructure.Membership m) {
        this.membership = m;
        this.structureId = m.structureId == null ? "" : m.structureId;
        this.kind = m.kind;
        this.role = m.role;
        Object geometry = SPLIT_RANGE.equals(m.kind) ? SplitRangeRules.geometry(m) : null;
        this.splitPoints = geometry != null;
        this.moreThanTwoValves = SPLIT_RANGE.equals(m.kind) && m.branches != null && m.branches.length > 2;
    }

    /** The judged Phase 5 role of the sample's own loop; null when none, or when the loop is a cascade member. */
    public static TypeRole of(CplmNormalizedSample s) {
        if (s == null || s.loopStructure == null) return null;
        if (CascadeRole.of(s) != null) return null;
        CplmLoopStructure.Membership m = TypeEvaluator.membership(s.loopStructure);
        return m == null ? null : new TypeRole(m);
    }

    public boolean ratio() {
        return RATIO.equals(kind);
    }

    public boolean split() {
        return SPLIT_RANGE.equals(kind);
    }

    public boolean override() {
        return OVERRIDE.equals(kind);
    }

    public boolean feedforward() {
        return FEEDFORWARD.equals(kind);
    }

    /**
     * What identifies the role for an open event: a change of any part censors the event (CONTEXT_CHANGED). For a split range
     * it includes whether the split points are set: with them the event's input is the controller output, without them the
     * standalone rule (VP when usable) - an event must not run under both.
     */
    public String signature() {
        String sig = structureId + "|" + kind + "|" + role;
        return split() ? sig + (splitPoints ? "|SPLIT_POINTS" : "|NO_SPLIT_POINTS") : sig;
    }
}
