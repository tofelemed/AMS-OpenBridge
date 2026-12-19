package com.ams.flink.cplm;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;

import java.util.ArrayList;
import java.util.List;

/**
 * CHG-416 (R02 17.1, "absent is not zero"): the tier metric keys the fused verdict publishes under the same name, and the
 * check of which of them a topic record lacks or holds as null. ShortFeature / LongDiag fromJson keep 0 in memory for those
 * (the record fields are primitives); {@code absentMetrics} carries the names so the gate result publishes them null.
 */
final class AbsentMetrics {
    private AbsentMetrics() { }

    /** The short-tier keys (CplmShortFeatureResult). */
    static final String[] SHORT_KEYS = {"auto_pct", "manual_pct", "mode_changes_per_h", "sp_min", "sp_max", "sp_range",
            "sp_changes_per_h", "mae", "rmse", "iae", "ise", "itae", "good_error_pct", "oce", "pv_std", "op_std",
            "effort_ratio_normalized", "gate2_band_eu", "gate4_warn_ratio", "gate4_high_ratio", "op_travel", "travel_per_day",
            "reversal_count", "reversals_per_hour", "region_out_of_band_pct"};

    /** The long-tier keys (CplmLongDiagnosticsResult). */
    static final String[] LONG_KEYS = {"acf_period_s", "acf_regularity", "acf_gamma0", "acf_zero_crossing_count",
            "acf_period_candidate_count", "fft_peak_bin", "fft_max_bin", "fft_peak_amplitude", "fft_peak_freq_hz", "fft_peak_period_s",
            "fft_peak_to_median", "fft_peak_ratio", "fft_total_energy", "fft_h2_amp", "fft_h3_amp", "fft_h5_amp",
            "harmonic_amplitude_ratio", "harmonic_energy_ratio", "spectral_entropy_bin_count", "spectral_entropy", "triangularity",
            "cycle_samples", "completed_cycles", "valid_cycles", "first_cycle_sse_sine", "first_cycle_sse_triangle", "horch_oddness",
            "horch_odd_sum", "horch_even_sum", "phase_area_norm_per_cycle", "phase_bbox_area", "phase_path_area", "window_area_norm",
            "corner_score_qualified", "valid_turning_angles", "validated_period_s", "op_range_pct", "freeze_run_samples",
            "pv_quantization_count", "pv_drift_per_day", "delta_pv_mean", "delta_pv_std", "spike_count", "sat_limit_dwell_samples",
            "sat_limit_dwell_s"};

    /** The keys of {@code keys} that {@code root} lacks or holds as null; null when none. */
    static List<String> of(JsonNode root, String[] keys) {
        List<String> out = null;
        for (String k : keys) {
            if (!root.hasNonNull(k)) {
                if (out == null) out = new ArrayList<>();
                out.add(k);
            }
        }
        return out;
    }
}
