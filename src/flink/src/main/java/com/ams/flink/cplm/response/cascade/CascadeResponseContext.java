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
    /**
     * CHG-447 (lab run 7, 20 Dec): a master's open-event samples whose slave mode was HELD - no partner sample within the 30 s
     * age limit (the job read the master's partition ahead of the slave's, as while catching up after a start), so the last
     * known mode stood in. Counted in {@link #closedSamples} too when the held state was CLOSED; the stamp names the count.
     */
    public int heldSamples;
    /** CHG-447: this loop's newest own sample time - a partner copy at or before it arrived late. */
    public long lastOwnTsMs;
    /**
     * CHG-447: a late partner copy showing the cascade not closed inside the open event - its instant (0 = none) and mode; the
     * next own sample censors the event CASCADE_NOT_CLOSED at that instant if it is still open.
     */
    public long lateNotClosedTsMs;
    public String lateNotClosedMode;

    public CascadeResponseContext() {
    }

    void runAs(CascadeRole r) {
        signature = r.signature();
        structureId = r.structureId;
        role = r.role;
        partnerLoopId = r.partnerLoopId;
    }

    void start(String eventId, long tsMs, String ownMode, String partnerMode, String state, boolean closed, boolean held) {
        openEventId = eventId;
        startTsMs = tsMs;
        startOwnMode = ownMode;
        startPartnerMode = partnerMode;
        startState = state;
        samples = 1;
        closedSamples = closed ? 1 : 0;
        heldSamples = held ? 1 : 0;
        clearLate();
    }

    void forgetEvent() {
        openEventId = null;
        startOwnMode = null;
        startPartnerMode = null;
        startState = null;
        startTsMs = 0;
        samples = 0;
        closedSamples = 0;
        heldSamples = 0;
        clearLate();
    }

    void clearLate() {
        lateNotClosedTsMs = 0;
        lateNotClosedMode = null;
    }

    boolean master() {
        return "MASTER".equals(role);
    }
}
