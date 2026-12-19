package com.ams.flink.cplm;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

/**
 * CPLM gate fusion output - matches CPLM reference manual section 5 minimum fields. The fields
 * live on {@link CplmGateResultFields}; this class owns the results-topic JSON.
 */
public class CplmGateResult extends CplmGateResultFields {
    private static final ObjectMapper MAPPER = new ObjectMapper();

    /**
     * P1-8 - see CplmShortFeatureResult.putMetric. metricsQualified is false when
     * the window failed G0 or had too few samples, so these performance metrics
     * were never computed and 0.0 is a lie rather than a measurement.
     */
    private void putMetric(ObjectNode out, String name, double value) {
        if (longMetricsQualified) out.put(name, value); else out.putNull(name);
    }

    private void putMetric(ObjectNode out, String name, int value) {
        if (longMetricsQualified) out.put(name, value); else out.putNull(name);
    }

    /**
     * P3-6 - PENDING is an internal "not set yet" sentinel, not a verdict. It
     * is not in GateDefs, no frontend map documents it, and it leaked into
     * stored rows wherever a tier never ran for a window (e.g. gates 5-11
     * before the first long window closes). Publicly, "this gate was never
     * evaluated" is NOT_EVALUATED - one vocabulary, already mapped everywhere.
     */
    /**
     * CHG-423 (R02 17.1, item M9): a metric of a gate that was not evaluated is absent (null), never a 0 standing in for
     * "not calculated"; a period of 0 s is never a measurement either.
     */
    private static void putGated(ObjectNode out, String name, double value, String gateStatus) {
        if (com.ams.flink.cplm.fusion.EligibilityStatus.notEvaluated(gateStatus) || !Double.isFinite(value)) out.putNull(name);
        else out.put(name, value);
    }

    private static void putPeriod(ObjectNode out, String name, double value, String gateStatus) {
        if (value > 0) putGated(out, name, value, gateStatus); else out.putNull(name);
    }

    /** CHG-416 (R02 17.1): a count of a gate that was not evaluated is absent (null), never a 0 standing in for "not counted". */
    private static void putGated(ObjectNode out, String name, int value, String gateStatus) {
        if (com.ams.flink.cplm.fusion.EligibilityStatus.notEvaluated(gateStatus)) out.putNull(name); else out.put(name, value);
    }

    /** CHG-415: a metric of a check the loop's declared measurement kind / class makes NOT_SUPPORTED is absent (null). */
    private boolean unsupported(String gate) {
        return com.ams.flink.cplm.structure.SupportScope.absent(this, gate);
    }

    private void putMetric(ObjectNode out, String name, double value, String gate) {
        if (unsupported(gate)) out.putNull(name); else putMetric(out, name, value);
    }

    private void putMetric(ObjectNode out, String name, int value, String gate) {
        if (unsupported(gate)) out.putNull(name); else putMetric(out, name, value);
    }

    /** CHG-415: a fused evidence score of a loop with no verdict (G15 NOT_SUPPORTED) is absent (null). */
    private void putScore(ObjectNode out, String name, double value) {
        if (unsupported("G15")) out.putNull(name); else out.put(name, value);
    }

    private static String pubStatus(String status) {
        return status == null || status.isEmpty() || "PENDING".equals(status)
                ? "NOT_EVALUATED" : status;
    }
    public String toJson() {
        ObjectNode out = MAPPER.createObjectNode();
        out.put("schemaVersion", 1);
        out.put("eventType", "CPLM_GATE_RESULT");
        out.put("calculationVersion", calculationVersion);
        out.put("dynamicsProfileVersion", dynamicsProfileVersion);
        out.put("sourceCommit", sourceCommit);
        out.put("jarSha256", jarSha256);
        out.put("contractVersion", contractVersion);
        ObjectNode runIds = out.putObject("method_run_ids");
        for (java.util.Map.Entry<String, String> e : methodRunIds.entrySet()) runIds.put(e.getKey(), e.getValue());
        out.put("bundle_hash", bundleHash);
        out.put("context_revision", contextRevision);
        out.put("evaluation_state", evaluationState);
        out.put("evaluation_reason", evaluationReason);
        out.put("purpose", purpose);
        if (analysisRunId == null) out.putNull("analysis_run_id"); else out.put("analysis_run_id", analysisRunId);
        out.put("dataset_hash", datasetHash);
        out.put("dynamics_class", dynamicsClass);
        out.put("profile_source", profileSource);
        out.put("gate_profile_id", gateProfileId);
        // P3-7 - "dynamic_class" (the speed class) is no longer published on
        // the public verdict: nothing ever read it, and the near-identical
        // name invited reading the wrong field. It stays on the internal
        // long-diagnostics topic and is encoded in gate_profile_id.
        out.put("stiction_signal", stictionSignal);
        out.put("gate2r_status", pubStatus(gate2rStatus));
        out.put("operating_region_valid", operatingRegionValid);
        out.put("persistence_agree_count", persistenceAgreeCount);
        out.put("persistence_windows_required", persistenceWindowsRequired);
        out.put("persistence_satisfied", persistenceSatisfied);
        if (configurationVersion != null && !configurationVersion.isEmpty()) {
            out.put("configurationVersion", configurationVersion);
        }
        out.put("loop_id", loopId);
        out.put("tagId", loopId);
        out.put("window_kind", windowKind);
        out.put("windowStartMs", windowStartMs);
        out.put("windowEndMs", windowEndMs);
        out.put("sample_period_sec", samplePeriodSec);
        out.put("expected_sample_count", expectedSampleCount);
        out.put("sample_count", sampleCount);
        if (coverageFromMs != null) {                                    // CHG-226: both, or neither (evaluations and replays)
            out.put("warming_up", warmingUp);
            out.put("coverage_from_ms", coverageFromMs.longValue());
        }

        out.put("completeness", completeness);
        out.put("bad_quality_pct", badQualityPct);
        out.put("unknown_quality_pct", unknownQualityPct);
        out.put("duplicate_timestamps", duplicateTimestamps);
        out.put("sampling_jitter", samplingJitter);
        out.put("gap_count", gapCount);
        out.put("max_gap_s", maxGapS);
        out.put("gate0_status", pubStatus(gate0Status));
        out.put("gate0_reason", gate0Reason);

        putMetric(out, "auto_pct", autoPct, "G1");
        putMetric(out, "manual_pct", manualPct, "G1");
        putMetric(out, "mode_changes_per_h", modeChangesPerHour, "G1");
        out.put("gate1_status", pubStatus(gate1Status));
        if (normalMode != null) {                                              // CHG-265: declared normal mode only
            out.put("normal_mode", normalMode);
            boolean g1 = longMetricsQualified && !unsupported("G1");               // CHG-415: no G1 = no mode share
            if (normalModePct != null && g1) out.put("normal_mode_pct", normalModePct.doubleValue());
            else out.putNull("normal_mode_pct");
            if (normalModeDetail != null && g1) normalModeDetail.write(out.putObject("normal_mode_detail"));
            else out.putNull("normal_mode_detail");                            // CHG-420: absent = not measured
        }
        if (statBasis != null) {                                               // CHG-424: irregular updates only
            out.put("stat_basis", statBasis);
            if (observedTimeS != null) out.put("observed_time_s", observedTimeS.doubleValue()); else out.putNull("observed_time_s");
        }

        putMetric(out, "sp_min", spMin, "G2");
        putMetric(out, "sp_max", spMax, "G2");
        putMetric(out, "sp_range", spRange, "G2");
        putMetric(out, "sp_changes_per_h", spChangesPerHour, "G2");
        out.put("gate2_status", pubStatus(gate2Status));

        putMetric(out, "mae", mae, "G3");
        putMetric(out, "rmse", rmse, "G3");
        putMetric(out, "iae", iae, "G3");
        putMetric(out, "ise", ise, "G3");
        putMetric(out, "itae", itae, "G3");
        putMetric(out, "good_error_pct", goodErrorPct, "G3");
        putMetric(out, "oce", oce, "G3");
        out.put("gate3_status", pubStatus(gate3Status));

        putMetric(out, "pv_std", pvStd, "G4");
        putMetric(out, "op_std", opStd, "G4");
        putMetric(out, "effort_ratio", effortRatio, "G4");
        putMetric(out, "effort_ratio_normalized", effortRatioNormalized, "G4");
        putMetric(out, "gate2_band_eu", gate2BandEu);
        out.put("gate2_band_source", gate2BandSource);
        if (activityRatioNorm != null && !unsupported("G4")) out.put("activity_ratio_norm", activityRatioNorm); else out.putNull("activity_ratio_norm");
        out.put("activity_basis", activityBasis);
        out.put("activity_reason", activityReason);
        putMetric(out, "gate4_warn_ratio", gate4WarnRatio);
        putMetric(out, "gate4_high_ratio", gate4HighRatio);
        putGated(out, "sat_limit_dwell_s", satLimitDwellS, gate10Status);               // CHG-416
        out.put("limit_source", limitSource);
        out.put("limit_dwell_warn_s", limitDwellWarnS);
        ArrayNode dwell = MAPPER.createArrayNode();
        for (com.ams.flink.cplm.engine.LimitMath.DwellEvent e : dwellEvents) {
            ObjectNode o = MAPPER.createObjectNode();
            o.put("start_ms", e.startMs); o.put("end_ms", e.endMs); o.put("duration_s", e.durationS);
            o.put("side", e.side); o.put("samples", e.samples);
            dwell.add(o);
        }
        out.set("dwell_events", dwell);
        ArrayNode freezes = MAPPER.createArrayNode();
        for (com.ams.flink.cplm.engine.LimitMath.FreezeEvent f : freezeEvents) {
            ObjectNode o = MAPPER.createObjectNode();
            o.put("start_ms", f.startMs); o.put("end_ms", f.endMs); o.put("duration_s", f.durationS); o.put("samples", f.samples);
            freezes.add(o);
        }
        out.set("freeze_events", freezes);
        out.put("freeze_material", freezeMaterial);
        out.put("gate11_reason", gate11Reason);
        out.set("open_conditions", (openConditions != null ? openConditions
                : com.ams.flink.cplm.condition.OpenConditions.none()).toJson(MAPPER));
        out.set("health_lanes", (healthLanes != null ? healthLanes
                : com.ams.flink.cplm.fusion.HealthLanes.none()).toJson(MAPPER));
        (verdictV2 != null ? verdictV2 : new com.ams.flink.cplm.fusion.FusionVerdictV2()).writeTo(out, MAPPER);
        out.put("result_revision", resultRevision);
        out.put("qualified_support_ms", qualifiedSupportMs);
        out.put("recovery_support_s", recoverySupportS);
        putMetric(out, "op_travel", opTravel);
        putMetric(out, "travel_per_day", travelPerDay);
        // CHG-426 (R02 8 / T46, item L7): a cascade master's OP is its slave's set point, so its total OP-command travel is
        // slave-demand movement, not valve travel (named only on a master; every other loop's JSON is unchanged)
        if (cascade != null && "MASTER".equals(cascade.role)) out.put("op_travel_meaning", "SLAVE_DEMAND_MOVEMENT");
        putMetric(out, "reversal_count", reversalCount);
        putMetric(out, "reversals_per_hour", reversalsPerHour);
        putMetric(out, "saturation_pct", saturationPct);
        out.put("gate4_status", pubStatus(gate4Status));

        putPeriod(out, "acf_period_s", acfPeriodS, gate5Status);
        putGated(out, "acf_regularity", acfRegularity, gate5Status);
        putGated(out, "acf_gamma0", acfGamma0, gate5Status);
        putGated(out, "acf_zero_crossing_count", acfZeroCrossingCount, gate5Status);     // CHG-416: counts too
        putGated(out, "acf_period_candidate_count", acfPeriodCandidateCount, gate5Status);
        out.put("gate5_status", pubStatus(gate5Status));

        putGated(out, "fft_peak_bin", fftPeakBin, gate6Status);
        putGated(out, "fft_max_bin", fftMaxBin, gate6Status);
        putGated(out, "fft_peak_amplitude", fftPeakAmplitude, gate6Status);
        putGated(out, "fft_peak_freq_hz", fftPeakFreqHz, gate6Status);
        putPeriod(out, "fft_peak_period_s", fftPeakPeriodS, gate6Status);
        putGated(out, "fft_peak_to_median", fftPeakToMedian, gate6Status);
        putGated(out, "fft_peak_ratio", fftPeakRatio, gate6Status);
        putGated(out, "fft_total_energy", fftTotalEnergy, gate6Status);
        putGated(out, "fft_h2_amp", fftH2Amp, gate6Status);
        putGated(out, "fft_h3_amp", fftH3Amp, gate6Status);
        putGated(out, "fft_h5_amp", fftH5Amp, gate6Status);
        putGated(out, "harmonic_amplitude_ratio", harmonicAmplitudeRatio, gate6Status);
        putGated(out, "harmonic_energy_ratio", harmonicEnergyRatio, gate6Status);
        putGated(out, "spectral_entropy_bin_count", spectralEntropyBinCount, gate6Status);
        putGated(out, "spectral_entropy", spectralEntropy, gate6Status);
        out.put("gate6_status", pubStatus(gate6Status));

        putGated(out, "triangularity", triangularity, gate7Status);
        putGated(out, "cycle_samples", cycleSamples, gate7Status);
        out.put("cycle_source", cycleSource);
        putGated(out, "completed_cycles", completedCycles, gate7Status);
        putGated(out, "valid_cycles", validCycles, gate7Status);
        putGated(out, "first_cycle_sse_sine", firstCycleSseSine, gate7Status);
        putGated(out, "first_cycle_sse_triangle", firstCycleSseTriangle, gate7Status);
        out.put("gate7_status", pubStatus(gate7Status));

        putGated(out, "horch_oddness", horchOddness, gate8Status);
        putGated(out, "horch_odd_sum", horchOddSum, gate8Status);
        putGated(out, "horch_even_sum", horchEvenSum, gate8Status);
        out.put("gate8_status", pubStatus(gate8Status));

        putGated(out, "phase_area_norm_per_cycle", phaseAreaNormPerCycle, gate9Status);
        putGated(out, "phase_bbox_area", phaseBboxArea, gate9Status);
        putGated(out, "phase_path_area", phasePathArea, gate9Status);
        putGated(out, "window_area_norm", windowAreaNorm, gate9Status);
        putGated(out, "corner_score", cornerScore, gate9Status);
        putGated(out, "corner_score_raw", cornerScoreRaw > 0 ? cornerScoreRaw : cornerScore, gate9Status);
        putGated(out, "corner_score_qualified", cornerScoreQualified, gate9Status);
        putGated(out, "valid_turning_angles", validTurningAngles, gate9Status);
        out.put("gate9_status", pubStatus(gate9Status));
        out.put("gate9_reason", gate9Reason);
        out.put("period_status", periodStatus);
        putPeriod(out, "validated_period_s", validatedPeriodS, gate5Status);
        out.put("period_reject_reason", periodRejectReason);
        out.put("gate2r_status", pubStatus(gate2rStatus));
        putMetric(out, "region_out_of_band_pct", regionOutOfBandPct, "G2r");
        putGated(out, "op_range_pct", opRangePct, gate10Status);
        out.put("gate10_valve_output", pubStatus(gate10Status));
        putGated(out, "sat_limit_dwell_samples", satLimitDwellSamples, gate10Status);
        out.put("sat_cycling_pattern", satCyclingPattern);
        putGated(out, "freeze_run_samples", freezeRunSamples, gate11Status);
        putMetric(out, "freeze_index_s", freezeIndexS);
        putGated(out, "pv_quantization_count", pvQuantizationCount, gate11Status);
        putGated(out, "pv_drift_per_day", pvDriftPerDay, gate11Status);
        putGated(out, "delta_pv_mean", deltaPvMean, gate11Status);
        putGated(out, "delta_pv_std", deltaPvStd, gate11Status);
        putGated(out, "spike_count", spikeCount, gate11Status);
        out.put("gate11_status", pubStatus(gate11Status));

        out.put("gate12_status", pubStatus(gate12Status));
        out.put("gate13_status", pubStatus(gate13Status));
        out.put("vp_available", vpAvailable);
        out.put("has_step_test_evidence", hasStepTestEvidence);
        out.put("has_peer_links", hasPeerLinks);
        com.ams.flink.cplm.engine.MethodEligibility.write(out.putObject("method_eligibility"), methodEligibility);
        out.put("gate13_method", gate13Method);
        out.put("gate13_reason", gate13Reason);
        if (interaction != null) interaction.write(out.putObject("interaction")); else out.putNull("interaction");
        if (cascade != null) cascade.write(out.putObject("cascade"));          // CHG-264: only for a cascade member
        if (structure != null) structure.write(out.putObject("structure"));    // CHG-360: only for a Phase 5 member
        out.put("long_metrics_qualified", longMetricsQualified);
        out.put("gate14_status", pubStatus(gate14Status));
        out.put("g14_confidence_cap", g14ConfidenceCap);
        putScore(out, "oscillation_score", oscillationScore);
        putScore(out, "fft_score", fftScore);
        putScore(out, "effort_score", effortScore);
        putScore(out, "stiction_score", stictionScore);
        putScore(out, "horch_score", horchScore);
        putScore(out, "geometry_score", geometryScore);
        putScore(out, "raw_final_element_score", rawFinalElementScore);
        putScore(out, "stiction_family_score", stictionFamilyScore);
        putScore(out, "oscillation_family_score", oscillationFamilyScore);
        putScore(out, "effort_family_score", effortFamilyScore);
        putScore(out, "geometry_family_score", geometryFamilyScore);
        out.put("stiction_qualified", stictionQualified);
        out.put("oscillation_qualified", oscillationQualified);
        out.put("effort_qualified", effortQualified);
        out.put("geometry_qualified", geometryQualified);
        out.put("selected_family", selectedFamily);
        putScore(out, "family_score", familyScore);
        out.put("gate15_status", pubStatus(gate15Status));
        out.put("status_reason", statusReason);

        out.put("diagnosis", diagnosis);
        out.put("severity", severity);
        out.put("confidence", confidence);
        out.put("recommendation", recommendation);
        if (insufficientEvidenceReason != null && !insufficientEvidenceReason.isEmpty()) {
            out.put("insufficient_evidence_reason", insufficientEvidenceReason);
        }

        ArrayNode flags = MAPPER.createArrayNode();
        for (String f : observabilityFlags) flags.add(f);
        out.set("observability_flags", flags);

        ArrayNode disq = MAPPER.createArrayNode();
        for (String d : familyDisqualifiers) disq.add(d);
        out.set("family_disqualifiers", disq);

        // CHG-423 (R02 17.1, item M9): the eligibility vocabulary for every gate that was not EVALUATED (absent = EVALUATED)
        com.ams.flink.cplm.fusion.EligibilityStatus.write(out.putObject("eligibility"), this);

        ObjectNode gates = MAPPER.createObjectNode();
        gates.put("G0", pubStatus(gate0Status));
        gates.put("G1", pubStatus(gate1Status));
        gates.put("G2", pubStatus(gate2Status));
        gates.put("G2r", pubStatus(gate2rStatus));
        gates.put("G3", pubStatus(gate3Status));
        gates.put("G4", pubStatus(gate4Status));
        gates.put("G5", pubStatus(gate5Status));
        gates.put("G6", pubStatus(gate6Status));
        gates.put("G7", pubStatus(gate7Status));
        gates.put("G8", pubStatus(gate8Status));
        gates.put("G9", pubStatus(gate9Status));
        gates.put("G10", pubStatus(gate10Status));
        gates.put("G11", pubStatus(gate11Status));
        gates.put("G12", pubStatus(gate12Status));
        gates.put("G13", pubStatus(gate13Status));
        gates.put("G14", pubStatus(gate14Status));
        gates.put("G15", pubStatus(gate15Status));
        out.set("gates", gates);

        // CHG-416: a value absent in the record this verdict was fused from stays absent (never the in-memory 0)
        if (absentMetrics != null) for (String k : absentMetrics) if (out.has(k)) out.putNull(k);
        return out.toString();
    }
}
