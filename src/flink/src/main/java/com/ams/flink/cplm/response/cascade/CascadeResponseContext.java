package com.ams.flink.cplm.response.cascade;

import java.io.Serializable;

/**
 * CHG-291 (loop types Phase 3, item 3.2): what a cascade member's System Response events are stamped with - the role it
 * ran under and, for the event open now, both loops' modes and the cascade state when it opened, and how many of its
 * samples saw the cascade CLOSED. Keyed state of the Response job, new in Phase 3 and written only for a cascade member
 * (a standalone loop never has one, so its path and its state are as before).
 *
 * A Flink POJO (public no-arg constructor, public fields of primitives and strings): no Kryo, POJO schema evolution.
 */
public class CascadeResponseContext implements Serializable {
    private static final long serialVersionUID = 1L;

    /** {@link CascadeRole#signature()} of the role the loop last ran under; null = not a member (the state is cleared). */
    public String signature;
    public String structureId, role, partnerLoopId;
    /** The open event this context follows; null = none. */
    public String openEventId;
    public String startOwnMode, startPartnerMode, startState;
    public long startTsMs;
    /** The open event's samples since it opened, and those that saw the cascade CLOSED. */
    public int samples, closedSamples;

    public CascadeResponseContext() {
    }

    void runAs(CascadeRole r) {
        signature = r.signature();
        structureId = r.structureId;
        role = r.role;
        partnerLoopId = r.partnerLoopId;
    }

    void start(String eventId, long tsMs, String ownMode, String partnerMode, String state, boolean closed) {
        openEventId = eventId;
        startTsMs = tsMs;
        startOwnMode = ownMode;
        startPartnerMode = partnerMode;
        startState = state;
        samples = 1;
        closedSamples = closed ? 1 : 0;
    }

    void forgetEvent() {
        openEventId = null;
        startOwnMode = null;
        startPartnerMode = null;
        startState = null;
        startTsMs = 0;
        samples = 0;
        closedSamples = 0;
    }

    boolean master() {
        return "MASTER".equals(role);
    }
}
