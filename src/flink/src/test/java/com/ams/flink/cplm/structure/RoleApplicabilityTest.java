package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.structure.RoleApplicability.Check;
import com.ams.flink.cplm.structure.RoleApplicability.Rule;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.junit.Test;

import java.io.File;
import java.util.ArrayList;
import java.util.Iterator;
import java.util.List;
import java.util.Map;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-265 / CHG-266 / CHG-272: the role table and pair thresholds match contracts/loop-roles/v1.json (the file cplm-api
 * serves), the engine applies only the cascade roles in Phase 2, and the normal-mode rule.
 */
public class RoleApplicabilityTest {
    private static final ObjectMapper M = new ObjectMapper();

    static File contractFile() {
        File dir = new File(System.getProperty("user.dir")).getAbsoluteFile();
        for (int i = 0; dir != null && i < 8; i++, dir = dir.getParentFile()) {
            File f = new File(dir, "contracts/loop-roles/v1.json");
            if (f.isFile()) return f;
        }
        File docker = new File("/contracts/loop-roles/v1.json");
        if (docker.isFile()) return docker;
        throw new AssertionError("contracts/loop-roles/v1.json not found above " + System.getProperty("user.dir"));
    }

    @Test
    public void theRoleTableIsTheContract() throws Exception {
        JsonNode roles = M.readTree(contractFile()).get("roles");
        assertEquals("same roles", RoleApplicability.table().keySet().size(), roles.size());
        for (Map.Entry<String, Map<Check, Rule>> e : RoleApplicability.table().entrySet()) {
            JsonNode r = roles.get(e.getKey());
            assertTrue(e.getKey(), r != null);
            for (Check c : Check.values()) {
                assertEquals(e.getKey() + " " + c, r.get("checks").get(c.name()).asText(), e.getValue().get(c).name());
            }
            JsonNode n = r.get("normal_mode_default");
            String want = n == null || n.isNull() ? null : n.asText();
            assertEquals(e.getKey() + " normal mode", want, RoleApplicability.normalModeDefaults().get(e.getKey()));
            boolean phase2 = r.get("engine_phase").asInt() == 2, phase5 = r.get("engine_phase").asInt() == 5;
            String[] kr = e.getKey().split("/");
            assertEquals(e.getKey() + " engine phase", phase2, RoleApplicability.engineApplies(kr[0], kr[1]));
            assertEquals(e.getKey() + " engine phase 5", phase5, RoleApplicability.phase5Applies(kr[0], kr[1]));
        }
    }

    @Test
    public void thePairThresholdsAreTheContract() throws Exception {
        JsonNode pair = M.readTree(contractFile()).get("pair");
        List<String> names = new ArrayList<>();
        for (Iterator<String> it = pair.fieldNames(); it.hasNext(); ) names.add(it.next());
        assertEquals(new ArrayList<>(RoleDefaults.values().keySet()), names);
        for (Map.Entry<String, Double> e : RoleDefaults.values().entrySet()) {
            assertEquals(e.getKey(), pair.get(e.getKey()).get("value").asDouble(), e.getValue(), 0.0);
        }
    }

    @Test
    public void everyRuleNameIsInTheContract() throws Exception {
        JsonNode rules = M.readTree(contractFile()).get("rules");
        for (Map<Check, Rule> row : RoleApplicability.table().values()) {
            for (Rule r : row.values()) assertTrue(r.name(), rules.has(r.name()));
        }
    }

    @Test
    public void onlyTheJudgedRolesChangeAnything() {
        for (Check c : Check.values()) {
            // CHG-355 (Phase 5): wild flow, valve block and feedforward input loops are judged as standalone loops
            assertEquals(Rule.AS_TODAY, RoleApplicability.rule("RATIO", "WILD_FLOW", c));
            assertEquals(Rule.AS_TODAY, RoleApplicability.rule("SPLIT_RANGE", "VALVE_A", c));
            assertEquals(Rule.AS_TODAY, RoleApplicability.rule("FEEDFORWARD", "FF_INPUT", c));
            assertEquals(Rule.AS_TODAY, RoleApplicability.rule(null, null, c));
            assertEquals(Rule.AS_TODAY, RoleApplicability.rule("CASCADE", "BOSS", c));
        }
        // the master: no valve, no effort; error and oscillation while closed
        assertEquals(Rule.OFF, RoleApplicability.rule("CASCADE", "MASTER", Check.VALVE_SHAPE));
        assertEquals(Rule.OFF, RoleApplicability.rule("CASCADE", "MASTER", Check.EFFORT));
        assertEquals(Rule.WHILE_CLOSED, RoleApplicability.rule("CASCADE", "MASTER", Check.CONTROL_ERROR));
        assertEquals(Rule.WHILE_CLOSED, RoleApplicability.rule("CASCADE", "MASTER", Check.OSCILLATION));
        assertEquals(Rule.AS_TODAY, RoleApplicability.rule("CASCADE", "MASTER", Check.SP_BEHAVIOUR));
        // the slave: its SP is the master's output; valve shape while it controls (closed or SP quiet, CHG-274), effort
        // while the SP is quiet
        assertEquals(Rule.OFF, RoleApplicability.rule("CASCADE", "SLAVE", Check.SP_BEHAVIOUR));
        assertEquals(Rule.WHILE_CLOSED_OR_SP_QUIET, RoleApplicability.rule("CASCADE", "SLAVE", Check.VALVE_SHAPE));
        assertEquals(Rule.WHILE_SP_QUIET, RoleApplicability.rule("CASCADE", "SLAVE", Check.EFFORT));
        assertEquals(Rule.AS_TODAY, RoleApplicability.rule("CASCADE", "SLAVE", Check.CONTROL_ERROR));
        assertEquals(Rule.AS_TODAY, RoleApplicability.rule("CASCADE", "SLAVE", Check.OSCILLATION));
        // CHG-355 (Phase 5)
        assertEquals(Rule.OFF, RoleApplicability.rule("RATIO", "RATIO_SLAVE", Check.SP_BEHAVIOUR));
        assertEquals(Rule.RATIO_FOLLOW, RoleApplicability.rule("RATIO", "RATIO_SLAVE", Check.CONTROL_ERROR));
        assertEquals(Rule.PER_VALVE, RoleApplicability.rule("SPLIT_RANGE", "MASTER", Check.VALVE_SHAPE));
        assertEquals(Rule.WHILE_SELECTED, RoleApplicability.rule("OVERRIDE", "CANDIDATE", Check.OSCILLATION));
        assertEquals(Rule.FF_REMOVED, RoleApplicability.rule("FEEDFORWARD", "SLAVE", Check.EFFORT));
        assertEquals(Rule.WHILE_FF_QUIET, RoleApplicability.rule("FEEDFORWARD", "SLAVE", Check.VALVE_SHAPE));
    }

    @Test
    public void theTypeThresholdsAndMemberSignalsAreTheContract() throws Exception {
        JsonNode root = M.readTree(contractFile());
        JsonNode types = root.get("types");
        List<String> names = new ArrayList<>();
        for (Iterator<String> it = types.fieldNames(); it.hasNext(); ) names.add(it.next());
        assertEquals(new ArrayList<>(TypeDefaults.values().keySet()), names);
        for (Map.Entry<String, Double> e : TypeDefaults.values().entrySet()) {
            assertEquals(e.getKey(), types.get(e.getKey()).get("value").asDouble(), e.getValue(), 0.0);
        }
        List<String> signals = new ArrayList<>();
        for (Iterator<String> it = root.get("member_signals").fieldNames(); it.hasNext(); ) signals.add(it.next());
        assertEquals(java.util.Arrays.asList(com.ams.flink.cplm.contract.TupleCodec.MEMBER_SIGNALS), signals);
        assertEquals(java.util.Arrays.asList(MemberSignals.WILD_FLOW, MemberSignals.RATIO_SP, MemberSignals.VP_B, MemberSignals.SEL,
                MemberSignals.FF, MemberSignals.FF_ON), signals);
    }

    @Test
    public void normalModeMembership() {
        String[][] yes = {{"AUT", "AUT"}, {"AUT", "CAS"}, {"AUT", "RCAS"}, {"AUT", "AUTO"}, {"CAS", "CAS"}, {"CAS", "RCAS"},
                {"CAS", "cascade"}, {"RCAS", "RCAS"}, {"MAN", "MAN"}, {"MAN", "ROUT"}};
        String[][] no = {{"CAS", "AUT"}, {"CAS", "MAN"}, {"CAS", "IMAN (CAS)"}, {"AUT", "IMAN"}, {"AUT", "MAN"}, {"AUT", "PRD"},
                {"RCAS", "CAS"}, {"MAN", "AUT"}, {"CAS", null}, {"CAS", "UNKNOWN"}, {null, "CAS"}, {"BOGUS", "CAS"}};
        for (String[] c : yes) assertTrue(c[0] + " / " + c[1], NormalMode.in(c[0], c[1]));
        for (String[] c : no) assertFalse(c[0] + " / " + c[1], NormalMode.in(c[0], c[1]));
    }

    @Test
    public void normalModeShareAndTheNewestDeclaration() {
        List<CplmNormalizedSample> s = new ArrayList<>();
        for (String m : new String[]{"CAS", "CAS", "AUT", "MAN"}) {
            CplmNormalizedSample x = new CplmNormalizedSample();
            x.mode = m;
            s.add(x);
        }
        assertEquals(0.5, NormalMode.share(s, "CAS"), 1e-12);
        assertEquals(0.75, NormalMode.share(s, "AUT"), 1e-12);
        assertNull("CHG-420: no time is unavailable, never 0", NormalMode.share(new ArrayList<>(), "CAS"));
        assertNull("no structure: nothing declared", NormalMode.declared(s));
        CplmLoopStructure st = new CplmLoopStructure();
        st.normalMode = "CAS";
        s.get(0).loopStructure = st;
        assertNull("only the newest sample counts", NormalMode.declared(s));
        s.get(3).loopStructure = st;
        assertEquals("CAS", NormalMode.declared(s));
    }
}
