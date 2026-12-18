package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.response.ResponseJobConfig;
import com.ams.flink.cplm.response.estimation.EstimatorRegistry;
import com.ams.flink.cplm.response.event.EventType;
import com.ams.flink.cplm.response.event.InputPathResolver;
import com.ams.flink.cplm.response.model.ModelFamily;
import com.ams.flink.cplm.structure.CascadeState;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-290 (loop types Phase 3, items 3.1 and 3.3): which samples of a cascade member are captured and against which input -
 * the master only while CLOSED (the slave's mode decides), against its OP as the slave's set point, never a VP; the slave in
 * AUT and in its normal mode CAS / RCAS, a CAS set-point step typed CASCADE_SP_STEP.
 */
public class CascadeResponseRulesTest {
    static final String MASTER_JSON = "{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"MASTER\",\"outputDrives\":\"SLAVE_SP\",\"partners\":[{\"loopId\":\"FIC1\",\"role\":\"SLAVE\"}]}]}";
    static final String SLAVE_JSON = "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"SLAVE\",\"outputDrives\":\"VALVE\",\"partners\":[{\"loopId\":\"TIC1\",\"role\":\"MASTER\"}]}]}";
    static final CascadeRole MASTER = CascadeRole.of(CplmLoopStructureParser.parse("TIC1", MASTER_JSON, null));
    static final CascadeRole SLAVE = CascadeRole.of(CplmLoopStructureParser.parse("FIC1", SLAVE_JSON, null));
    static final String[] MODES = {"AUT", "CAS", "RCAS", "MAN", "IMAN", "TRK", "O/S", "PRD", "ROUT", "IMAN (AUT)", null, "XYZ"};

    @Test
    public void theRolesComeFromTheConfirmedCascadeOnly() {
        assertTrue(MASTER.master());
        assertEquals("FIC1", MASTER.partnerLoopId);
        assertEquals("OUTER", MASTER.model());
        assertFalse(SLAVE.master());
        assertEquals("INNER", SLAVE.model());
        assertNull("no structure", CascadeRole.of((com.ams.flink.cplm.CplmLoopStructure) null));
        String split = MASTER_JSON.replace("CASCADE", "SPLIT_RANGE").replace("MASTER", "VALVE_A").replace("SLAVE", "VALVE_B");
        assertNull("a split range is not a cascade", CascadeRole.of(CplmLoopStructureParser.parse("TIC1", split, null)));
        String alone = MASTER_JSON.replace("{\"loopId\":\"FIC1\",\"role\":\"SLAVE\"}", "");
        assertNull("a master with no slave partner", CascadeRole.of(CplmLoopStructureParser.parse("TIC1", alone, null)));
    }

    @Test
    public void theMasterIsCapturedOnlyWhileTheCascadeIsClosed() {
        ResponseJobConfig cfg = new ResponseJobConfig();
        for (String slave : MODES) {
            for (String master : MODES) {
                RoleInput in = CascadeResponseRules.input(MASTER, master, slave, cfg);
                boolean closed = CascadeState.of(slave, master) == CascadeState.CLOSED;
                assertEquals(slave + "/" + master, closed, in.capture);
                assertTrue("never a VP", in.forceOp);
                assertTrue("leaving CLOSED censors CASCADE_NOT_CLOSED", in.cascadeLeave);
                assertEquals(CascadeResponseRules.COMMAND_PATH_MASTER, in.commandPath);
                assertFalse(in.remoteReference);
            }
        }
        assertTrue(CascadeResponseRules.input(MASTER, "AUT", "CAS", cfg).capture);
        assertFalse("the gateway's set mode AUT on the master does not make an open cascade closed",
                CascadeResponseRules.input(MASTER, "AUT", "AUT", cfg).capture);
        assertFalse("no partner sample: unknown, not closed", CascadeResponseRules.input(MASTER, "AUT", null, cfg).capture);
    }

    @Test
    public void theSlaveIsCapturedInAutAndInItsNormalModeCascade() {
        ResponseJobConfig cfg = new ResponseJobConfig();
        for (String own : MODES) {
            RoleInput in = CascadeResponseRules.input(SLAVE, own, "AUT", cfg);
            boolean remote = "CAS".equals(own) || "RCAS".equals(own);
            boolean expected = remote || "AUT".equals(own);
            assertEquals(own, expected, in.capture);
            assertEquals(own, remote, in.remoteReference);
            assertFalse(in.forceOp);
            assertFalse(in.cascadeLeave);
            assertNull("the slave keeps its own command path (its valve)", in.commandPath);
        }
        assertEquals("the master's mode does not decide the slave's capture",
                CascadeResponseRules.input(SLAVE, "CAS", "MAN", cfg).capture, CascadeResponseRules.input(SLAVE, "CAS", "AUT", cfg).capture);
    }

    @Test
    public void theStateIsReadFromTheSlavesModeOnBothSides() {
        assertEquals(CascadeState.CLOSED, CascadeResponseRules.state(MASTER, "AUT", "CAS"));
        assertEquals(CascadeState.CLOSED, CascadeResponseRules.state(SLAVE, "CAS", "AUT"));
        assertEquals(CascadeState.OPEN, CascadeResponseRules.state(MASTER, "IMAN", "AUT"));
        assertEquals(CascadeState.OPEN, CascadeResponseRules.state(SLAVE, "AUT", "IMAN"));
        assertEquals(CascadeState.UNKNOWN, CascadeResponseRules.state(SLAVE, "CAS", null));
    }

    @Test
    public void theMasterIsModelledAgainstTheSlaveSetPointNotAValve() {
        InputPathResolver.Resolution r = InputPathResolver.resolve(CascadeResponseRules.COMMAND_PATH_MASTER, false, false);
        assertEquals(InputPathResolver.Path.SLAVE_SP_TO_PV, r.path);
        assertTrue("its OP is the slave's set point while closed", r.uAppliedAvailable);
        assertEquals("MASTER_OP_IS_THE_SLAVE_SP_WHILE_CLOSED", r.reason);
        assertEquals("a VP never applies to the master", InputPathResolver.Path.SLAVE_SP_TO_PV,
                InputPathResolver.resolve(CascadeResponseRules.COMMAND_PATH_MASTER, true, false).path);
        // legal with the input available; the old rule (no applied input) is unchanged
        assertNotNull(EstimatorRegistry.forPath(InputPathResolver.Path.SLAVE_SP_TO_PV, EventType.SERVO_STEP, ModelFamily.FOPDT, true));
        assertEquals("PEM_REQUIRED_FOR_CLOSED_LOOP",
                EstimatorRegistry.legality(InputPathResolver.Path.SLAVE_SP_TO_PV, EventType.SERVO_STEP, ModelFamily.FOPDT, true));
        assertNull(EstimatorRegistry.forPath(InputPathResolver.Path.SLAVE_SP_TO_PV, EventType.SERVO_STEP, ModelFamily.FOPDT, false));
        assertNull(EstimatorRegistry.forPath(InputPathResolver.Path.SLAVE_SP_TO_PV, EventType.INPUT_TEST, ModelFamily.FOPDT));
        assertFalse(InputPathResolver.resolve("OP_TO_SLAVE_SP", false, false).uAppliedAvailable);
        // every other path keeps its legality whatever the flag
        for (InputPathResolver.Path p : new InputPathResolver.Path[] {InputPathResolver.Path.OP_TO_PV, InputPathResolver.Path.VP_TO_PV}) {
            for (EventType t : EventType.values()) {
                assertEquals(EstimatorRegistry.legality(p, t, ModelFamily.FOPDT), EstimatorRegistry.legality(p, t, ModelFamily.FOPDT, true));
                assertEquals(EstimatorRegistry.legality(p, t, ModelFamily.FOPDT), EstimatorRegistry.legality(p, t, ModelFamily.FOPDT, false));
            }
        }
        assertEquals("a slave's CAS step is a closed-loop servo step", "PEM_REQUIRED_FOR_CLOSED_LOOP",
                EstimatorRegistry.legality(InputPathResolver.Path.OP_TO_PV, EventType.CASCADE_SP_STEP, ModelFamily.FOPDT));
    }
}
