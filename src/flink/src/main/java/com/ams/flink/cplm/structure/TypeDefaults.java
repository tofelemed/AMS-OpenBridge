package com.ams.flink.cplm.structure;

import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.Map;

/**
 * CHG-355 (loop types Phase 5): the thresholds of the ratio, split range, override and feedforward rules - the engine's
 * copy of contracts/loop-roles/v1.json {@code types} (TypeRulesContractTest compares them). Like {@link RoleDefaults},
 * deliberately not Gate Configuration catalogue properties (the catalogue hash must not move).
 */
public final class TypeDefaults {

    public static final double RATIO_LOW_WILD_FLOW_PCT_OF_SPAN = 5.0;
    public static final double RATIO_LOW_WILD_FLOW_SHARE_OF_MAX = 0.05;
    public static final double RATIO_ERROR_BAND_PCT = 5.0;
    public static final double RATIO_ERROR_MAX_SHARE = 0.20;
    public static final double SPLIT_DEAD_BAND_PP = 2.0;
    public static final double SPLIT_CROSSINGS_PER_HOUR_FLAG = 6.0;
    public static final double VALVE_STUCK_BAND_PP = 0.5;
    public static final double VALVE_STUCK_DEMAND_MOVE_PP = 5.0;
    public static final double SELECTED_THRESHOLD = 0.5;
    public static final double FF_QUIET_BAND_PCT = 0.5;
    public static final double FF_QUIET_HOLD_S = 60;
    public static final double FF_EXPLAINED_MIN_SHARE = 0.30;
    public static final double MEMBER_SIGNAL_MAX_AGE_S = 30;
    /** R02 (CHG-402, item L3): a position within the mismatch band of any command value of the last this many seconds follows. */
    public static final double VP_LAG_TOLERANCE_S = 3;
    /** R02 (CHG-409, item L4): selector switches per hour that flag OVERRIDE_SELECTOR_CHATTER. */
    public static final double SELECTOR_CHATTER_SWITCHES_PER_HOUR = 6;

    private static final Map<String, Double> VALUES;

    static {
        Map<String, Double> v = new LinkedHashMap<>();
        v.put("ratio_low_wild_flow_pct_of_span", RATIO_LOW_WILD_FLOW_PCT_OF_SPAN);
        v.put("ratio_low_wild_flow_share_of_max", RATIO_LOW_WILD_FLOW_SHARE_OF_MAX);
        v.put("ratio_error_band_pct", RATIO_ERROR_BAND_PCT);
        v.put("ratio_error_max_share", RATIO_ERROR_MAX_SHARE);
        v.put("split_dead_band_pp", SPLIT_DEAD_BAND_PP);
        v.put("split_crossings_per_hour_flag", SPLIT_CROSSINGS_PER_HOUR_FLAG);
        v.put("valve_stuck_band_pp", VALVE_STUCK_BAND_PP);
        v.put("valve_stuck_demand_move_pp", VALVE_STUCK_DEMAND_MOVE_PP);
        v.put("selected_threshold", SELECTED_THRESHOLD);
        v.put("ff_quiet_band_pct", FF_QUIET_BAND_PCT);
        v.put("ff_quiet_hold_s", FF_QUIET_HOLD_S);
        v.put("ff_explained_min_share", FF_EXPLAINED_MIN_SHARE);
        v.put("member_signal_max_age_s", MEMBER_SIGNAL_MAX_AGE_S);
        v.put("vp_lag_tolerance_s", VP_LAG_TOLERANCE_S);
        v.put("selector_chatter_switches_per_hour", SELECTOR_CHATTER_SWITCHES_PER_HOUR);
        VALUES = Collections.unmodifiableMap(v);
    }

    private TypeDefaults() {
    }

    /** Every type threshold by its contract name. */
    public static Map<String, Double> values() {
        return VALUES;
    }
}
