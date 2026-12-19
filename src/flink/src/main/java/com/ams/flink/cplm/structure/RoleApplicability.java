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
 * CHG-274: a slave's valve shape is judged while it controls - cascade closed or SP quiet). Phase 2 applies the cascade
 * rows ({@link #engineApplies}); Phase 5 (CHG-355) the ratio slave, split-range controller, override candidate and
 * feedforward controlled-loop rows ({@link #phase5Applies}, {@link TypeVerdict}).
 */
public final class RoleApplicability {

    public enum Check { MODE, SP_BEHAVIOUR, REGION_LIMITS, CONTROL_ERROR, EFFORT, OSCILLATION, VALVE_SHAPE, RESPONSE, INTERACTION }

    public enum Rule { AS_TODAY, OFF, WHILE_CLOSED, WHILE_SP_QUIET, WHILE_CLOSED_OR_SP_QUIET, PAIR, PHASE_3, PHASE_5,
        // CHG-355 (loop types Phase 5)
        RATIO_FOLLOW, PER_VALVE, WHILE_SELECTED, FF_REMOVED, WHILE_FF_QUIET, INNER_MODEL, SIDE_MODELS, FF_INPUT, LINK }

    public static final String CASCADE_MASTER = "CASCADE/MASTER";
    public static final String CASCADE_SLAVE = "CASCADE/SLAVE";
    public static final String RATIO_SLAVE = "RATIO/RATIO_SLAVE";
    public static final String SPLIT_CONTROLLER = "SPLIT_RANGE/MASTER";
    public static final String OVERRIDE_CANDIDATE = "OVERRIDE/CANDIDATE";
    public static final String FF_CONTROLLED = "FEEDFORWARD/SLAVE";

    private static final Map<String, Map<Check, Rule>> TABLE;
    private static final Map<String, String> NORMAL_MODE_DEFAULTS;

    static {
        Map<String, Map<Check, Rule>> t = new LinkedHashMap<>();
        t.put(CASCADE_MASTER, row(Rule.AS_TODAY, Rule.AS_TODAY, Rule.AS_TODAY, Rule.WHILE_CLOSED,
                Rule.OFF, Rule.WHILE_CLOSED, Rule.OFF, Rule.PHASE_3, Rule.PAIR));
        t.put(CASCADE_SLAVE, row(Rule.AS_TODAY, Rule.OFF, Rule.AS_TODAY, Rule.AS_TODAY,
                Rule.WHILE_SP_QUIET, Rule.AS_TODAY, Rule.WHILE_CLOSED_OR_SP_QUIET, Rule.PHASE_3, Rule.PAIR));
        // CHG-355 (loop types Phase 5): the four judged roles of the other structures (wild flow, feedforward input and valve
        // block loops have no row: they are judged as standalone loops)
        t.put(RATIO_SLAVE, row(Rule.AS_TODAY, Rule.OFF, Rule.AS_TODAY, Rule.RATIO_FOLLOW,
                Rule.WHILE_SP_QUIET, Rule.AS_TODAY, Rule.WHILE_SP_QUIET, Rule.INNER_MODEL, Rule.LINK));
        t.put(SPLIT_CONTROLLER, row(Rule.AS_TODAY, Rule.AS_TODAY, Rule.PER_VALVE, Rule.AS_TODAY,
                Rule.PER_VALVE, Rule.AS_TODAY, Rule.PER_VALVE, Rule.SIDE_MODELS, Rule.LINK));
        t.put(OVERRIDE_CANDIDATE, row(Rule.WHILE_SELECTED, Rule.AS_TODAY, Rule.WHILE_SELECTED, Rule.WHILE_SELECTED,
                Rule.WHILE_SELECTED, Rule.WHILE_SELECTED, Rule.WHILE_SELECTED, Rule.WHILE_SELECTED, Rule.LINK));
        t.put(FF_CONTROLLED, row(Rule.AS_TODAY, Rule.AS_TODAY, Rule.AS_TODAY, Rule.AS_TODAY,
                Rule.FF_REMOVED, Rule.AS_TODAY, Rule.WHILE_FF_QUIET, Rule.FF_INPUT, Rule.LINK));
        TABLE = Collections.unmodifiableMap(t);
        Map<String, String> n = new LinkedHashMap<>();
        n.put(CASCADE_MASTER, "AUT");
        n.put(CASCADE_SLAVE, "CAS");
        n.put(RATIO_SLAVE, "CAS");
        n.put(SPLIT_CONTROLLER, null);
        n.put(OVERRIDE_CANDIDATE, null);
        n.put(FF_CONTROLLED, null);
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

    /** CHG-355: whether the Phase 5 engine judges this role (ratio slave, split-range controller, override candidate, ff loop). */
    public static boolean phase5Applies(String kind, String role) {
        String k = key(kind, role);
        return RATIO_SLAVE.equals(k) || SPLIT_CONTROLLER.equals(k) || OVERRIDE_CANDIDATE.equals(k) || FF_CONTROLLED.equals(k);
    }

    /** The rule for one check; AS_TODAY for a role the engine does not apply or does not know. */
    public static Rule rule(String kind, String role, Check check) {
        if (!engineApplies(kind, role) && !phase5Applies(kind, role)) return Rule.AS_TODAY;
        Map<Check, Rule> row = TABLE.get(key(kind, role));
        Rule r = row == null ? null : row.get(check);
        return r == null ? Rule.AS_TODAY : r;
    }
}
