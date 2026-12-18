package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.health.HealthEffects;
import com.ams.flink.cplm.health.HealthModes;
import com.ams.flink.cplm.health.HealthTimeline;
import com.ams.flink.cplm.health.LoopBindings;
import com.ams.flink.cplm.structure.CauseRules.Cause;
import com.ams.flink.cplm.structure.CauseRules;
import com.ams.flink.cplm.structure.PairAssessment;
import com.ams.flink.cplm.structure.PairHealthInput;
import org.junit.Test;

import static com.ams.flink.cplm.health.H2Fixtures.HOUR;
import static com.ams.flink.cplm.health.H2Fixtures.T0;
import static com.ams.flink.cplm.health.H2Fixtures.binding;
import static com.ams.flink.cplm.health.H2Fixtures.bindings;
import static com.ams.flink.cplm.health.H2Fixtures.interval;
import static com.ams.flink.cplm.health.H2Fixtures.lane;
import static com.ams.flink.cplm.health.H2Fixtures.list;
import static com.ams.flink.cplm.health.H2Fixtures.of;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * Loop types H2.2 (CHG-303): structure dependencies. Each loop of a cascade holds its partner's transmitter and
 * positioner as PARTNER_PV / PARTNER_VP lanes, so both loops reach the same cause from the device states: a failed slave
 * transmitter puts the problem on the slave and limits the master ("limited by partner"); Phase 2's hook
 * ({@link PairHealthInput}) is now wired from the lanes.
 */
public class H2StructureHealthTest {
    static final String MASTER = "TIC10403", SLAVE = "FIC10401";
    private static final long END = T0 + 36 * HOUR, START = END - 12 * HOUR;

    /** A closed pair whose Phase 2 rules (without device states) decided SLAVE_VALVE. */
    static PairAssessment slaveValvePair() {
        PairAssessment a = new PairAssessment();
        a.masterLoopId = MASTER;
        a.slaveLoopId = SLAVE;
        a.closedShare = 0.97;
        a.masterBadShare = 0;
        a.slaveVpState = "VP_NOT_FOLLOWING";
        a.slaveCyclesAlone = "TRUE";
        a.followState = "FOLLOWS";
        a.speedRatioState = "GOOD";
        CauseRules.decide(a, PairHealthInput.NONE, START, END, () -> true);
        return a;
    }

    /** One loop's lanes: its own PV and positioner, the partner's PV and positioner, each in the given state. */
    private static HealthTimeline lanes(String own, String other, String mode, String ownPv, String ownVp, String partnerPv, String partnerVp) {
        LoopBindings lb = bindings(own, of(
                binding("pv", "PV", "PRIMARY", "TT-" + own, T0, null, null),
                binding("vp", "VP", "PRIMARY", "ZV-" + own, T0, null, null),
                binding("ppv@" + own, "PARTNER_PV", "DEPENDENCY", "TT-" + other, T0, null, other),
                binding("pvp@" + own, "PARTNER_VP", "DEPENDENCY", "ZV-" + other, T0, null, other)), mode, T0);
        return HealthTimeline.of(list(
                lane(lb, 0, interval("TT-" + own, ownPv, T0, null), T0),
                lane(lb, 1, interval("ZV-" + own, ownVp, T0, null), T0),
                lane(lb, 2, interval("TT-" + other, partnerPv, T0, null), T0),
                lane(lb, 3, interval("ZV-" + other, partnerVp, T0, null), T0)));
    }

    private static HealthLanes applied(HealthTimeline t) {
        return HealthFusion.choose(t, START, END).applied;
    }

    @Test
    public void aFailedSlaveTransmitter_isTheSlavesProblem_andLimitsTheMaster() {
        assertEquals(Cause.SLAVE_VALVE.name(), slaveValvePair().cause);
        // the master's view: its own devices fine, the slave's transmitter failed
        HealthLanes master = applied(lanes(MASTER, SLAVE, HealthModes.ENFORCE, "OK", "OK", "F", "OK"));
        assertTrue(HealthEffects.effects(master).contains(HealthEffects.LIMITED_BY_PARTNER));
        assertFalse("a partner's device never excludes this loop's window", master.pvIneligible());
        PairAssessment fromMaster = slaveValvePair();
        assertTrue(HealthVerdict.applyToPair(fromMaster, master, MASTER, START, END));
        assertEquals(Cause.INSTRUMENT.name(), fromMaster.cause);
        assertEquals(SLAVE, fromMaster.causeLoopId);
        assertEquals(MASTER, fromMaster.affectedLoopId);
        assertEquals(SLAVE, fromMaster.countedOnLoopId);

        // the slave's view reaches the same cause
        HealthLanes slave = applied(lanes(SLAVE, MASTER, HealthModes.ENFORCE, "F", "OK", "OK", "OK"));
        assertTrue(slave.pvIneligible());
        PairAssessment fromSlave = slaveValvePair();
        assertTrue(HealthVerdict.applyToPair(fromSlave, slave, SLAVE, START, END));
        assertEquals(fromMaster.cause, fromSlave.cause);
        assertEquals(fromMaster.causeLoopId, fromSlave.causeLoopId);
        assertEquals(fromMaster.countedOnLoopId, fromSlave.countedOnLoopId);
    }

    @Test
    public void aFailedMasterTransmitter_isCountedOnTheMaster() {
        PairAssessment a = slaveValvePair();
        HealthLanes slave = applied(lanes(SLAVE, MASTER, HealthModes.ENFORCE, "OK", "OK", "F", "OK"));
        assertTrue(HealthVerdict.applyToPair(a, slave, SLAVE, START, END));
        assertEquals(Cause.INSTRUMENT.name(), a.cause);
        assertEquals(MASTER, a.countedOnLoopId);
        assertTrue(a.causeReason.contains("master transmitter"));
    }

    @Test
    public void aFailedSlavePositioner_turnsSlaveValveIntoInstrument() {
        PairAssessment a = slaveValvePair();
        HealthLanes master = applied(lanes(MASTER, SLAVE, HealthModes.ENFORCE, "OK", "OK", "OK", "F"));
        assertTrue(HealthVerdict.applyToPair(a, master, MASTER, START, END));
        assertEquals(Cause.INSTRUMENT.name(), a.cause);
        assertEquals(SLAVE, a.countedOnLoopId);
        assertTrue(a.causeReason.contains("positioner"));
    }

    @Test
    public void healthyDevices_orWatchOnly_leaveThePhase2CauseAlone() {
        PairAssessment a = slaveValvePair();
        assertFalse(HealthVerdict.applyToPair(a, applied(lanes(MASTER, SLAVE, HealthModes.ENFORCE, "OK", "OK", "OK", "OK")), MASTER, START, END));
        assertEquals(Cause.SLAVE_VALVE.name(), a.cause);
        PairAssessment w = slaveValvePair();
        assertFalse("WATCH: no lanes applied", HealthVerdict.applyToPair(w, applied(lanes(MASTER, SLAVE, HealthModes.WATCH, "OK", "OK", "F", "F")), MASTER, START, END));
        assertEquals(Cause.SLAVE_VALVE.name(), w.cause);
        // PairHealthInput.NONE (the Phase 2 default) still says UNKNOWN for both questions
        assertEquals(PairHealthInput.Validity.UNKNOWN, PairHealthInput.NONE.positioner(SLAVE, START, END));
    }

    @Test
    public void thePairInput_readsPartnerLanesOnlyForThatPartner() {
        HealthLanes master = applied(lanes(MASTER, SLAVE, HealthModes.ENFORCE, "OK", "OK", "F", "OK"));
        PairHealthInput in = HealthEffects.pairInput(master, MASTER);
        assertEquals(PairHealthInput.Validity.VALID, in.measurement(MASTER, START, END));
        assertEquals(PairHealthInput.Validity.INVALID, in.measurement(SLAVE, START, END));
        assertEquals(PairHealthInput.Validity.UNKNOWN, in.measurement("OTHER", START, END));
        assertEquals(PairHealthInput.Validity.VALID, in.positioner(SLAVE, START, END));
    }
}
