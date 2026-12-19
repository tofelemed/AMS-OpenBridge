package com.ams.flink.cplm.structure;

import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.Map;

/**
 * CHG-272 (loop types Phase 2, item 2.8): the pair thresholds, the engine's copy of contracts/loop-roles/v1.json
 * {@code pair} block. RoleDefaultsContractTest reads that file and fails when a value here drifts from it; cplm-api
 * serves the same file at GET /api/v1/cpm/structures/role-defaults.
 *
 * Deliberately NOT gate-configuration catalogue properties: a new catalogue property changes the catalogue hash the
 * running job announces (the 24 Nov "gate config lost at restart" class of problem), and no standalone loop may see a
 * change. Making them editable per site or per loop is an owner decision for Phase 6.
 */
public final class RoleDefaults {

    public static final double CLOSED_TARGET_SHARE = 0.95;
    public static final double CAUSE_MIN_CLOSED_SHARE = 0.90;
    public static final double ROLE_JUDGED_MIN_SHARE = 0.70;
    public static final double MASK_FULL_SHARE = 0.90;
    public static final double LINK_TOLERANCE_PCT_OF_SPAN = 1.0;
    public static final double LINK_MISMATCH_MAX_SHARE = 0.20;
    public static final double FOLLOW_BAND_PCT_OF_SPAN = 3.0;
    public static final double FOLLOW_OUTSIDE_MAX_SHARE = 0.10;
    public static final double FOLLOW_MAX_LAG_S = 600;
    public static final double SPEED_RATIO_GOOD = 4.0;
    public static final double SPEED_RATIO_PREFERRED = 10.0;
    public static final double SPEED_RATIO_POOR_MAX = 3.0;
    public static final double LIMIT_TOLERANCE_PP = 5.0;
    public static final double SLAVE_LIMITED_MIN_SHARE = 0.05;
    public static final double SP_QUIET_BAND_PCT_OF_SPAN = 0.5;
    public static final double SP_QUIET_HOLD_S = 60;
    public static final double INSTRUMENT_BAD_SHARE = 0.50;
    public static final double SAME_PERIOD_TOLERANCE = 0.20;
    public static final double PARTNER_MAX_AGE_S = 30;
    public static final double WHO_LEADS_MIN_XCORR = 0.5;
    public static final double VP_MISMATCH_PP = 5.0;
    public static final double VP_MISMATCH_MIN_SHARE = 0.20;
    /**
     * CHG-275: the master "swings" at an instant when its output (the slave SP) cycles in the slave's period band and its
     * peak-to-peak over one cycle around the instant is at least this (pp of the master output range); slave limit time and
     * follow error then count toward master tuning, not the slave ({@link MasterSwing}).
     */
    public static final double MASTER_SWING_MIN_PP = 10.0;

    /** The fewest aligned samples a pair figure needs before it says anything (below: NOT_RESOLVABLE). */
    public static final int MIN_PAIR_SAMPLES = 32;

    private static final Map<String, Double> VALUES;

    static {
        Map<String, Double> v = new LinkedHashMap<>();
        v.put("closed_target_share", CLOSED_TARGET_SHARE);
        v.put("cause_min_closed_share", CAUSE_MIN_CLOSED_SHARE);
        v.put("role_judged_min_share", ROLE_JUDGED_MIN_SHARE);
        v.put("mask_full_share", MASK_FULL_SHARE);
        v.put("link_tolerance_pct_of_span", LINK_TOLERANCE_PCT_OF_SPAN);
        v.put("link_mismatch_max_share", LINK_MISMATCH_MAX_SHARE);
        v.put("follow_band_pct_of_span", FOLLOW_BAND_PCT_OF_SPAN);
        v.put("follow_outside_max_share", FOLLOW_OUTSIDE_MAX_SHARE);
        v.put("follow_max_lag_s", FOLLOW_MAX_LAG_S);
        v.put("speed_ratio_good", SPEED_RATIO_GOOD);
        v.put("speed_ratio_preferred", SPEED_RATIO_PREFERRED);
        v.put("speed_ratio_poor_max", SPEED_RATIO_POOR_MAX);
        v.put("limit_tolerance_pp", LIMIT_TOLERANCE_PP);
        v.put("slave_limited_min_share", SLAVE_LIMITED_MIN_SHARE);
        v.put("sp_quiet_band_pct_of_span", SP_QUIET_BAND_PCT_OF_SPAN);
        v.put("sp_quiet_hold_s", SP_QUIET_HOLD_S);
        v.put("instrument_bad_share", INSTRUMENT_BAD_SHARE);
        v.put("same_period_tolerance", SAME_PERIOD_TOLERANCE);
        v.put("partner_max_age_s", PARTNER_MAX_AGE_S);
        v.put("who_leads_min_xcorr", WHO_LEADS_MIN_XCORR);
        v.put("vp_mismatch_pp", VP_MISMATCH_PP);
        v.put("vp_mismatch_min_share", VP_MISMATCH_MIN_SHARE);
        v.put("master_swing_min_pp", MASTER_SWING_MIN_PP);
        VALUES = Collections.unmodifiableMap(v);
    }

    private RoleDefaults() {
    }

    /** Every pair threshold by its contract name (the contract test compares this map with the file). */
    public static Map<String, Double> values() {
        return VALUES;
    }
}
