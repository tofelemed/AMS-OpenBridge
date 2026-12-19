package com.ams.flink.cplm.health;

import org.junit.Test;

import java.util.Arrays;
import java.util.Collections;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * v2.5 Task 1H.4 (spec v6 §4.5; NR-037, NR-038, NR-040, NR-042, NR-045): the per-device state
 * machine turns observations into status INTERVALS. An interval begins at the supported observed
 * time and ends on an explicit newer state, a freshness expiry or a source-offline boundary; a
 * clear needs a complete verified empty state; an old sequence never overwrites newer state; a
 * late correction is a revision that keeps the original belief.
 */
public class DeviceStateMachineTest {
    private static final long T0 = 1_758_000_000_000L;
    private static final long MIN = 60_000L;

    private static HealthObservation snapshot(long observedMs, long verifiedMs, long epoch, long seq, boolean complete,
                                              List<String> flags, String collection, String impact) {
        HealthObservation o = new HealthObservation();
        o.tenantId = "default"; o.site = "hdpe"; o.sourceId = "instr-prm-1"; o.deviceId = "TT-1";
        o.messageKind = "STATE_SNAPSHOT"; o.observationId = "obs-" + observedMs + "-" + seq;
        o.producerEpoch = epoch; o.sequence = seq; o.stateRevision = seq; o.stateComplete = complete;
        o.observedAtMs = observedMs; o.verifiedAtMs = verifiedMs; o.publishedAtMs = verifiedMs; o.receivedAtMs = verifiedMs + 100;
        o.scanIntervalS = 30;
        o.activeFlags = new java.util.ArrayList<>(flags);
        o.collectionState = collection; o.measurementImpact = impact; o.nativeStatus = String.join(",", flags);
        return o;
    }

    private static HealthObservation event(HealthObservation base, long epoch, long seq, String changeKind, String corrects) {
        HealthObservation e = base;
        e.messageKind = "STATE_EVENT"; e.producerEpoch = epoch; e.sequence = seq; e.changeKind = changeKind;
        e.correctsObservationId = corrects; e.observationId = "evt-" + seq;
        return e;
    }

    private static HealthObservation.Diagnostic diag(String id, List<String> flags, List<String> affected, String impact) {
        HealthObservation.Diagnostic d = new HealthObservation.Diagnostic();
        d.diagnosticId = id; d.nativeCode = id; d.flags = new java.util.ArrayList<>(flags);
        d.affectedVariableIds = new java.util.ArrayList<>(affected); d.measurementImpact = impact; d.firstObservedAtMs = T0;
        return d;
    }

    @Test
    public void aSnapshotOpensAnIntervalAtItsObservedTimeAndANewerStateClosesIt() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        List<DeviceStateMachine.Transition> t1 = m.apply(snapshot(T0, T0, 1, 0, true, Arrays.asList("F"), "VERIFIED", "INVALID"), T0 + 1000);
        assertEquals(1, t1.size());
        assertEquals("OPEN", t1.get(0).kind);
        HealthInterval open = t1.get(0).interval;
        assertEquals(T0, open.fromMs);
        assertNull(open.toMs);
        assertEquals(Collections.singletonList("F"), open.activeFlags);
        assertEquals("VERIFIED", open.collectionState);

        List<DeviceStateMachine.Transition> t2 = m.apply(snapshot(T0 + 5 * MIN, T0 + 5 * MIN, 1, 1, true, Collections.emptyList(), "VERIFIED", "VALID"), T0 + 5 * MIN + 1000);
        assertEquals(2, t2.size());
        assertEquals("CLOSE", t2.get(0).kind);
        assertEquals(Long.valueOf(T0 + 5 * MIN), t2.get(0).interval.toMs);
        assertEquals("NEWER_STATE", t2.get(0).interval.boundaryKind);
        assertEquals("OPEN", t2.get(1).kind);
        assertTrue(t2.get(1).interval.activeFlags.isEmpty());
        assertEquals(HealthInterval.NO_ACTIVE_DIAGNOSTIC, t2.get(1).interval.healthStateId);
    }

    @Test
    public void nr037AClearNeedsACompleteVerifiedEmptyState() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(snapshot(T0, T0, 1, 0, true, Arrays.asList("F"), "VERIFIED", "INVALID"), T0 + 1000);
        // an INCOMPLETE empty state is not a clear: the flags are retained, impact UNKNOWN
        List<DeviceStateMachine.Transition> t = m.apply(snapshot(T0 + MIN, T0 + MIN, 1, 1, false, Collections.emptyList(), "VERIFIED", "UNKNOWN"), T0 + MIN + 1000);
        HealthInterval cur = m.current();
        assertEquals(Collections.singletonList("F"), cur.activeFlags);
        assertEquals("UNKNOWN", cur.measurementImpact);
        assertFalse(HealthInterval.NO_ACTIVE_DIAGNOSTIC.equals(cur.healthStateId));
        // a complete verified empty state clears
        m.apply(snapshot(T0 + 2 * MIN, T0 + 2 * MIN, 1, 2, true, Collections.emptyList(), "VERIFIED", "VALID"), T0 + 2 * MIN + 1000);
        assertEquals(HealthInterval.NO_ACTIVE_DIAGNOSTIC, m.current().healthStateId);
    }

    @Test
    public void nr038AStaleRetainedSnapshotIsStaleNotAFreshClearAndFreshnessExpiryClosesAnInterval() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        // verified two hours before it was applied: retained old data delivered fresh
        long verified = T0 - 2 * 3600_000L;
        List<DeviceStateMachine.Transition> late = m.apply(snapshot(verified, verified, 1, 0, true, Collections.emptyList(), "VERIFIED", "VALID"), T0);
        assertEquals("STALE", m.current().collectionState);
        // CHG-412 (R02 14.1, H8): judged at event time - fresh while it was fresh, stale from its own expiry, not from "now"
        assertEquals(3, late.size());
        assertEquals("VERIFIED", late.get(0).interval.collectionState);
        assertEquals(verified, late.get(0).interval.fromMs);
        assertEquals(Long.valueOf(verified + 2 * MIN + 1), late.get(1).interval.toMs);
        assertEquals(verified + 2 * MIN + 1, m.current().fromMs);
        assertFalse(HealthInterval.NO_ACTIVE_DIAGNOSTIC.equals(m.current().healthStateId));

        DeviceStateMachine m2 = new DeviceStateMachine(2 * MIN);
        m2.apply(snapshot(T0, T0, 1, 0, true, Arrays.asList("M"), "VERIFIED", "VALID"), T0 + 1000);
        assertTrue(m2.onTimer(T0 + MIN).isEmpty());                          // within 3 x 30 s? no: 2 min site minimum
        List<DeviceStateMachine.Transition> exp = m2.onTimer(T0 + 3 * MIN);
        assertEquals(2, exp.size());
        assertEquals("FRESHNESS_EXPIRED", exp.get(0).interval.boundaryKind);
        assertEquals("STALE", m2.current().collectionState);
        assertEquals(Collections.singletonList("M"), m2.current().activeFlags);   // last observed status retained
    }

    @Test
    public void nr040AnOldSequenceOrOldEpochNeverOverwritesNewerStateAndANewEpochNeedsASnapshot() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(snapshot(T0, T0, 2, 5, true, Arrays.asList("S"), "VERIFIED", "DEGRADED"), T0 + 1000);
        assertTrue(m.apply(snapshot(T0 + MIN, T0 + MIN, 2, 3, true, Collections.emptyList(), "VERIFIED", "VALID"), T0 + MIN).isEmpty());
        assertEquals(Collections.singletonList("S"), m.current().activeFlags);
        assertTrue(m.apply(snapshot(T0 + MIN, T0 + MIN, 1, 99, true, Collections.emptyList(), "VERIFIED", "VALID"), T0 + MIN).isEmpty());
        assertEquals(Collections.singletonList("S"), m.current().activeFlags);
        // an event of a newer epoch without that epoch's snapshot is ignored
        HealthObservation ev = event(snapshot(T0 + 2 * MIN, T0 + 2 * MIN, 3, 0, true, Collections.emptyList(), "VERIFIED", "VALID"), 3, 0, "STATE_RESYNC", null);
        assertTrue(m.apply(ev, T0 + 2 * MIN).isEmpty());
        // the snapshot of epoch 3 supersedes
        assertEquals(2, m.apply(snapshot(T0 + 3 * MIN, T0 + 3 * MIN, 3, 1, true, Collections.emptyList(), "VERIFIED", "VALID"), T0 + 3 * MIN).size());
        assertEquals(HealthInterval.NO_ACTIVE_DIAGNOSTIC, m.current().healthStateId);
    }

    @Test
    public void nr042AVariableSpecificFaultCarriesItsAffectedVariables() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        HealthObservation o = snapshot(T0, T0, 1, 0, true, Arrays.asList("F"), "VERIFIED", "INVALID");
        o.diagnostics.add(diag("occ-1", Collections.singletonList("F"), Collections.singletonList("FIC1.PV"), "INVALID"));
        m.apply(o, T0 + 1000);
        assertEquals(Collections.singletonList("FIC1.PV"), m.current().affectedVariableIds);
    }

    @Test
    public void sourceOfflineClosesTheIntervalAndTheNextSnapshotReopens() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(snapshot(T0, T0, 1, 0, true, Arrays.asList("M"), "VERIFIED", "VALID"), T0 + 1000);
        List<DeviceStateMachine.Transition> off = m.sourceOffline(T0 + MIN);
        assertEquals("SOURCE_OFFLINE", off.get(0).interval.boundaryKind);
        assertEquals("OFFLINE", m.current().collectionState);
        assertEquals(Collections.singletonList("M"), m.current().activeFlags);
        m.apply(snapshot(T0 + 2 * MIN, T0 + 2 * MIN, 1, 1, true, Arrays.asList("M"), "VERIFIED", "VALID"), T0 + 2 * MIN);
        assertEquals("VERIFIED", m.current().collectionState);
    }

    @Test
    public void nr045ALateCorrectionIsARevisionThatKeepsTheOriginalBeliefAndDoesNotMoveTheCurrentState() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(snapshot(T0, T0, 1, 0, true, Collections.emptyList(), "VERIFIED", "VALID"), T0);
        m.apply(snapshot(T0 + 10 * MIN, T0 + 10 * MIN, 1, 1, true, Arrays.asList("F"), "VERIFIED", "INVALID"), T0 + 10 * MIN);
        // the source later says the failure actually began at T0 + 4 min
        HealthObservation corr = event(snapshot(T0 + 4 * MIN, T0 + 11 * MIN, 1, 2, true, Arrays.asList("F"), "VERIFIED", "INVALID"), 1, 2, "LATE_CORRECTION", "obs-" + (T0 + 10 * MIN) + "-1");
        List<DeviceStateMachine.Transition> t = m.apply(corr, T0 + 11 * MIN);
        assertEquals(1, t.size());
        assertEquals("REVISION", t.get(0).kind);
        assertEquals(2, t.get(0).interval.revision);
        assertEquals(T0 + 4 * MIN, t.get(0).interval.fromMs);
        assertEquals(Collections.singletonList("F"), t.get(0).interval.activeFlags);
        // the live state is unchanged: still the F interval that began at T0 + 10 min, revision 1
        assertEquals(T0 + 10 * MIN, m.current().fromMs);
        assertEquals(1, m.current().revision);
    }

    @Test
    public void anIdenticalStateObservedAgainRefreshesTheIntervalInsteadOfOpeningANewOne() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        HealthObservation first = snapshot(T0, T0, 1, 0, true, Arrays.asList("F"), "VERIFIED", "INVALID");
        List<DeviceStateMachine.Transition> t1 = m.apply(first, T0 + 1000);
        assertEquals(1, t1.size());
        assertEquals("OPEN", t1.get(0).kind);

        // the same state again: a heartbeat snapshot and an event restating the post-state
        HealthObservation again = snapshot(T0 + 30 * 1000, T0 + 30 * 1000, 1, 1, true, Arrays.asList("F"), "VERIFIED", "INVALID");
        assertTrue("identical snapshot must not open a new interval", m.apply(again, T0 + 31 * 1000).isEmpty());
        HealthObservation restated = event(again, 1, 2, "DIAGNOSTIC_RAISED", null);
        assertTrue("an event restating the same post-state must not open a new interval", m.apply(restated, T0 + 32 * 1000).isEmpty());

        // a genuinely different state closes the one interval that was open and opens the next
        HealthObservation cleared = snapshot(T0 + 60 * 1000, T0 + 60 * 1000, 1, 3, true, Collections.emptyList(), "VERIFIED", "VALID");
        List<DeviceStateMachine.Transition> t2 = m.apply(cleared, T0 + 61 * 1000);
        assertEquals(2, t2.size());
        assertEquals("CLOSE", t2.get(0).kind);
        assertEquals(Long.valueOf(T0 + 60 * 1000), t2.get(0).interval.toMs);
        assertEquals("OPEN", t2.get(1).kind);
        assertEquals(HealthInterval.NO_ACTIVE_DIAGNOSTIC, t2.get(1).interval.healthStateId);
    }

    // --- R02 review (CHG-412, H8): freshness at event time; observation time apart from receipt time ---

    private static final long SEC = 1000L;

    /** The GOOD heartbeat of a 15 s scan (window 3 x 15 s = 45 s), observed and verified at {@code at}. */
    private static HealthObservation good(long at, long seq) {
        HealthObservation o = snapshot(at, at, 1, seq, true, Collections.emptyList(), "VERIFIED", "VALID");
        o.scanIntervalS = 15;
        return o;
    }

    /** T30 / R02 14.1: an alive gateway, a dead field poller - stale from the observation's age; a retained copy never refreshes. */
    @Test
    public void t30_retainedGoodIsNotAFreshObservation() {
        long ten = T0;                                                      // "10:00:00"
        DeviceStateMachine m = new DeviceStateMachine(SEC);
        assertEquals("VERIFIED", m.apply(good(ten, 0), ten + SEC).get(0).interval.collectionState);
        List<DeviceStateMachine.Transition> exp = m.onTimer(ten + 50 * SEC);
        assertEquals("stale once older than 45 s", Long.valueOf(ten + 45 * SEC + 1), exp.get(0).interval.toMs);
        assertEquals("STALE", m.current().collectionState);
        // the retained message received again at 10:01 (republished with a new sequence) does not reset the observation time
        HealthObservation retained = good(ten, 1);
        retained.receivedAtMs = ten + 60 * SEC;
        assertTrue(m.apply(retained, ten + 60 * SEC).isEmpty());
        assertEquals("STALE", m.current().collectionState);
        assertEquals(ten, m.current().verifiedAtMs);

        // CPA restarts at 12:00 and receives the retained GOOD: fresh for the span it really was, stale from its own expiry
        DeviceStateMachine restarted = new DeviceStateMachine(SEC);
        List<DeviceStateMachine.Transition> t = restarted.apply(retained, ten + 2 * 3600 * SEC);
        assertEquals(3, t.size());
        assertEquals("VERIFIED", t.get(0).interval.collectionState);
        assertEquals(ten, t.get(0).interval.fromMs);
        assertEquals("FRESHNESS_EXPIRED", t.get(1).interval.boundaryKind);
        assertEquals(Long.valueOf(ten + 45 * SEC + 1), t.get(1).interval.toMs);
        assertEquals("STALE", restarted.current().collectionState);
        assertEquals(ten + 45 * SEC + 1, restarted.current().fromMs);
    }

    /** T31 / R02 14.2: an unchanged value with confirmed observations is not stale. */
    @Test
    public void t31_anUnchangedStateWithConfirmedObservationsIsNotStale() {
        DeviceStateMachine m = new DeviceStateMachine(SEC);
        m.apply(good(T0, 0), T0 + SEC);
        for (int k = 1; k <= 20; k++) {
            long at = T0 + k * 30 * SEC;
            assertTrue("the same state again continues the interval", m.apply(good(at, k), at + SEC).isEmpty());
            assertTrue("never stale while confirmed", m.onTimer(at + 40 * SEC).isEmpty());
        }
        assertEquals("VERIFIED", m.current().collectionState);
        assertEquals("one interval for the whole run", T0, m.current().fromMs);
    }

    /** R02 14.1 / 15: a catch-up replay (records processed long after they were verified) never reads stale between records. */
    @Test
    public void h8_aReplayDoesNotMakeHistoryStaleBecauseItRunsToday() {
        long now = T0 + 24 * 3600 * SEC;                                    // the replay runs a day later
        DeviceStateMachine m = new DeviceStateMachine(SEC);
        List<DeviceStateMachine.Transition> all = new java.util.ArrayList<>();
        for (int k = 0; k < 10; k++) {
            all.addAll(m.apply(good(T0 + k * 30 * SEC, k), now));
            all.addAll(m.onTimer(now));
        }
        assertEquals("the first record opens fresh at its own time", "VERIFIED", all.get(0).interval.collectionState);
        java.util.Map<String, HealthInterval> latest = new java.util.LinkedHashMap<>();
        for (DeviceStateMachine.Transition t : all) latest.put(t.interval.fromMs + "|" + t.interval.revision, t.interval);
        for (HealthInterval i : latest.values()) {
            if (!"STALE".equals(i.collectionState) || i.toMs == null) continue;
            assertEquals("no stale time between confirmed records", i.fromMs, (long) i.toMs);
        }
        assertEquals("stale only after the last record's own window", T0 + 9 * 30 * SEC + 45 * SEC + 1, m.current().fromMs);
    }

    /** R02 14: observation time (the source saw it) and receipt time (CPA got it) are kept apart, with source and mapping. */
    @Test
    public void observationTimeAndReceiptTimeAreKeptApart() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        HealthObservation o = snapshot(T0, T0, 1, 0, true, Arrays.asList("F"), "VERIFIED", "INVALID");
        o.receivedAtMs = T0 + 7 * SEC;
        o.mappingVersion = "prm-1";
        HealthObservation.Diagnostic d = diag("evt-9", Collections.singletonList("F"), Collections.emptyList(), "INVALID");
        d.nativeCode = "50"; d.nativeCategory = "F"; d.message = "Sensor failure";
        o.diagnostics.add(d);
        HealthInterval i = m.apply(o, T0 + 8 * SEC).get(0).interval;
        assertEquals(T0, i.observedAtMs);
        assertEquals(T0 + 7 * SEC, i.receivedAtMs);
        assertEquals("instr-prm-1", i.sourceId);
        assertEquals("prm-1", i.mappingVersion);
        assertEquals("50 (F): Sensor failure", i.diagnostics.get(0).describe());
        // the context record carries them, and the bounded jobs read them back
        String json = LoopHealthContext.deviceInterval(H2Fixtures.M, i, "OPEN", T0 + 8 * SEC);
        HealthInterval back = HealthHistory.deviceInterval(json);
        assertEquals(T0, back.observedAtMs);
        assertEquals(T0 + 7 * SEC, back.receivedAtMs);
        assertEquals("prm-1", back.mappingVersion);
        assertEquals("50 (F): Sensor failure", back.diagnostics.get(0).describe());
    }

    /** Review fix (fail-closed): without a newer verification a refresh is dropped, a message that may say anything worse goes on. */
    @Test
    public void t30_aSameVerificationMessageThatSaysAnythingWorseIsNotDroppedAsACopy() {
        HealthObservation[] worse = {
                snapshot(T0, T0, 1, 1, true, Collections.emptyList(), "STALE", "VALID"),      // the source says stale
                snapshot(T0, T0, 1, 1, true, Collections.emptyList(), "VERIFIED", "UNKNOWN"), // impact no longer known
                snapshot(T0, T0, 1, 1, false, Collections.emptyList(), "VERIFIED", "VALID")   // incomplete
        };
        for (HealthObservation w : worse) {
            DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
            m.apply(snapshot(T0, T0, 1, 0, true, Collections.emptyList(), "VERIFIED", "VALID"), T0);
            assertFalse(m.apply(w, T0 + SEC).isEmpty());
            assertFalse("never left looking healthier than the evidence",
                    "VERIFIED".equals(m.current().collectionState) && "VALID".equals(m.current().measurementImpact));
        }
        // a true copy is still dropped
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(snapshot(T0, T0, 1, 0, true, Collections.emptyList(), "VERIFIED", "VALID"), T0);
        assertTrue(m.apply(snapshot(T0, T0, 1, 1, true, Collections.emptyList(), "VERIFIED", "VALID"), T0 + SEC).isEmpty());
    }

    /** Review fix (fail-closed): a late correction is VERIFIED only while its verification was fresh, STALE after. */
    @Test
    public void h8_aRevisionTurnsStaleAtItsOwnExpiry() {
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(snapshot(T0, T0, 1, 0, true, Collections.emptyList(), "VERIFIED", "VALID"), T0);
        m.apply(snapshot(T0 + 10 * MIN, T0 + 10 * MIN, 1, 1, true, Arrays.asList("F"), "VERIFIED", "INVALID"), T0 + 10 * MIN);
        HealthObservation corr = event(snapshot(T0 + MIN, T0 + MIN, 1, 2, true, Arrays.asList("F"), "VERIFIED", "INVALID"),
                1, 2, "LATE_CORRECTION", "obs-" + (T0 + 10 * MIN) + "-1");
        List<DeviceStateMachine.Transition> t = m.apply(corr, T0 + 11 * MIN);
        long staleAt = T0 + MIN + m.freshnessWindowMs() + 1;
        assertEquals(2, t.size());
        assertEquals("REVISION", t.get(0).kind);
        assertEquals("VERIFIED", t.get(0).interval.collectionState);
        assertEquals(T0 + MIN, t.get(0).interval.fromMs);
        assertEquals(Long.valueOf(staleAt), t.get(0).interval.toMs);
        assertEquals("REVISION", t.get(1).kind);
        assertEquals("STALE", t.get(1).interval.collectionState);
        assertEquals("UNKNOWN", t.get(1).interval.measurementImpact);
        assertEquals(staleAt, t.get(1).interval.fromMs);
        assertEquals(Long.valueOf(T0 + 10 * MIN), t.get(1).interval.toMs);
        assertEquals(t.get(0).interval.revision, t.get(1).interval.revision);
        assertEquals("the live state is untouched", T0 + 10 * MIN, m.current().fromMs);
    }
}
