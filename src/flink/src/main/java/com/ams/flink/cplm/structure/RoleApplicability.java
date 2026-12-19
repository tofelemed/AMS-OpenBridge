package com.ams.flink.cplm.structure;

import java.util.Collections;
import java.util.EnumMap;
import java.util.LinkedHashMap;
import java.util.Map;

/**
 * CHG-266 (loop types Phase 2, item 2.3): which checks apply to which role - the SME note's table 2.3, the engine's
 * copy of contracts/loop-roles/v1.json {@code roles} (RoleDefaultsContractTest compares the two).
 *
 * OFF means not applicable: the check is published as NOT_APPLICABLE, never passed or failed, and it never affects the
 * verdict. WHILE_CLOSED / WHILE_SP_QUIET / WHILE_CLOSED_OR_SP_QUIET are the masks of item 2.4 (RoleVerdict.blocked;
 * CHG-274: a slave's valve shape is judged while it controls - cascade closed or SP quiet). In Phase 2 the engine applies
 * the table to CASCADE / MASTER and CASCADE / SLAVE only ({@link #engineApplies}); the other roles are listed for
 * Phase 5 and judged as today (their structures cannot be confirmed in this release).
 */
public final class RoleApplicability {

    public enum Check { MODE, SP_BEHAVIOUR, REGION_LIMITS, CONTROL_ERROR, EFFORT, OSCILLATION, VALVE_SHAPE, RESPONSE, INTERACTION }

    public enum Rule { AS_TODAY, OFF, WHILE_CLOSED, WHILE_SP_QUIET, WHILE_CLOSED_OR_SP_QUIET, PAIR, PHASE_3, PHASE_5 }

    public static final String CASCADE_MASTER = "CASCADE/MASTER";
    public static final String CASCADE_SLAVE = "CASCADE/SLAVE";

    private static final Map<String, Map<Check, Rule>> TABLE;
    private static final Map<String, String> NORMAL_MODE_DEFAULTS;

    static {
        Map<String, Map<Check, Rule>> t = new LinkedHashMap<>();
        t.put(CASCADE_MASTER, row(Rule.AS_TODAY, Rule.AS_TODAY, Rule.AS_TODAY, Rule.WHILE_CLOSED,
                Rule.OFF, Rule.WHILE_CLOSED, Rule.OFF, Rule.PHASE_3, Rule.PAIR));
        t.put(CASCADE_SLAVE, row(Rule.AS_TODAY, Rule.OFF, Rule.AS_TODAY, Rule.AS_TODAY,
                Rule.WHILE_SP_QUIET, Rule.AS_TODAY, Rule.WHILE_CLOSED_OR_SP_QUIET, Rule.PHASE_3, Rule.PAIR));
        t.put("RATIO/RATIO_SLAVE", row(Rule.AS_TODAY, Rule.OFF, Rule.AS_TODAY, Rule.PHASE_5,
                Rule.PHASE_5, Rule.AS_TODAY, Rule.PHASE_5, Rule.PHASE_5, Rule.PHASE_5));
        t.put("SPLIT_RANGE/VALVE_A", row(Rule.AS_TODAY, Rule.AS_TODAY, Rule.PHASE_5, Rule.AS_TODAY,
                Rule.PHASE_5, Rule.AS_TODAY, Rule.PHASE_5, Rule.PHASE_5, Rule.PHASE_5));
        t.put("OVERRIDE/CANDIDATE", row(Rule.PHASE_5, Rule.AS_TODAY, Rule.PHASE_5, Rule.PHASE_5,
                Rule.PHASE_5, Rule.PHASE_5, Rule.PHASE_5, Rule.PHASE_5, Rule.PHASE_5));
        t.put("FEEDFORWARD/FF_INPUT", row(Rule.AS_TODAY, Rule.AS_TODAY, Rule.AS_TODAY, Rule.AS_TODAY,
                Rule.PHASE_5, Rule.PHASE_5, Rule.PHASE_5, Rule.PHASE_5, Rule.PHASE_5));
        TABLE = Collections.unmodifiableMap(t);
        Map<String, String> n = new LinkedHashMap<>();
        n.put(CASCADE_MASTER, "AUT");
        n.put(CASCADE_SLAVE, "CAS");
        n.put("RATIO/RATIO_SLAVE", "CAS");
        n.put("SPLIT_RANGE/VALVE_A", null);
        n.put("OVERRIDE/CANDIDATE", null);
        n.put("FEEDFORWARD/FF_INPUT", null);
        NORMAL_MODE_DEFAULTS = Collections.unmodifiableMap(n);
    }

    private RoleApplicability() {
    }

    private static Map<Check, Rule> row(Rule mode, Rule sp, Rule region, Rule error, Rule effort, Rule osc, Rule valve,
                                        Rule response, Rule interaction) {
        Map<Check, Rule> m = new EnumMap<>(Check.class);
        m.put(Check.MODE, mode);
        m.put(Check.SP_BEHAVIOUR, sp);
        m.put(Check.REGION_LIMITS, region);
        m.put(Check.CONTROL_ERROR, error);
        m.put(Check.EFFORT, effort);
        m.put(Check.OSCILLATION, osc);
        m.put(Check.VALVE_SHAPE, valve);
        m.put(Check.RESPONSE, response);
        m.put(Check.INTERACTION, interaction);
        return Collections.unmodifiableMap(m);
    }

    /** "KIND/ROLE", e.g. CASCADE/SLAVE. */
    public static String key(String kind, String role) {
        return (kind == null ? "" : kind) + "/" + (role == null ? "" : role);
    }

    /** The whole table (contract test). */
    public static Map<String, Map<Check, Rule>> table() {
        return TABLE;
    }

    /** The role's normal mode when the registry declares none (contract {@code normal_mode_default}). */
    public static Map<String, String> normalModeDefaults() {
        return NORMAL_MODE_DEFAULTS;
    }

    /** Whether the Phase 2 engine applies the role rules to this role (cascade master and slave only). */
    public static boolean engineApplies(String kind, String role) {
        String k = key(kind, role);
        return CASCADE_MASTER.equals(k) || CASCADE_SLAVE.equals(k);
    }

    /** The rule for one check; AS_TODAY for a role the engine does not apply yet or does not know. */
    public static Rule rule(String kind, String role, Check check) {
        if (!engineApplies(kind, role)) return Rule.AS_TODAY;
        Map<Check, Rule> row = TABLE.get(key(kind, role));
        Rule r = row == null ? null : row.get(check);
        return r == null ? Rule.AS_TODAY : r;
    }
}
