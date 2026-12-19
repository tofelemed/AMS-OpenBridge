package com.ams.flink.cplm.structure;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.io.Serializable;

/**
 * CHG-264..CHG-271 (loop types Phase 2): what one cascade window says about the pair, carried on the long result and the
 * fused verdict as {@code cascade} (absent on every loop outside a cascade - the parity rule).
 *
 * Two parts. The PAIR part (state shares, measures, cause) is computed from both loops' samples only, so the master's
 * and the slave's records carry the same values. The OWN part (role, judged share, exclusion, masked control error) is
 * this loop's view of it. A plain Flink POJO; NaN = not resolvable (written as JSON null).
 */
public class PairAssessment implements Serializable {
    private static final long serialVersionUID = 1L;
    public static final String METHOD_ID = "cascade-pair/v1";

    public String methodId = METHOD_ID;
    public String structureId;
    public String masterLoopId;
    public String slaveLoopId;
    public int samples;

    // ── state (2.1) ───────────────────────────────────────────────
    public String dominantState = CascadeState.UNKNOWN.name();
    public double closedShare, masterManualShare, masterNotControllingShare, openShare, openSlaveManualShare;
    public double primaryDirectShare, slaveNotControllingShare, unknownShare, unexpectedMasterModeShare;
    /** R02 H5 (CHG-391): the share with the slave in RCAS - set point from a computer, no closed-pair claim. */
    public double supervisorySpShare;
    /**
     * R02 H5 (CHG-391): the raw mode values of the window that are no vocabulary word (distinct, at most 8): those instants
     * read UNKNOWN (reason {@link CompoundMode#MODE_NOT_IN_VOCABULARY}), never a guess. Null = a record before R02.
     */
    public String[] unmappedModes;
    public double spQuietShare;
    /**
     * CHG-274: the share of slave instants that are CLOSED or have a quiet SP - the period the slave's valve shape is judged
     * on (inner flow loops are judged while they control on the master's moving SP). NaN = a record written before CHG-274
     * (the fusion stage then falls back to {@link #spQuietShare}, the old rule).
     */
    public double slaveValveMaskShare = Double.NaN;

    // ── pair measures (2.5) ───────────────────────────────────────
    /**
     * OK / UNEXPLAINED_DEMAND_MISMATCH / NOT_RESOLVABLE (R02 L2, CHG-398: the declared transforms applied first; a mismatch
     * is "unexplained", never a confirmed scaling fault). A record before R02 may still say CHECK_LINK_OR_SCALING.
     */
    public String linkState = "NOT_RESOLVABLE";
    public double linkMismatchShare = Double.NaN;
    /** FOLLOWS / NOT_FOLLOWING / NOT_RESOLVABLE. */
    public String followState = "NOT_RESOLVABLE";
    public double followOutsideShare = Double.NaN;
    public double followLagS = Double.NaN;
    /** GOOD / ACCEPTABLE / POOR / NOT_RESOLVABLE; basis INTEGRAL_TIME (Phase 3 replaces it with the models). */
    public String speedRatioState = "NOT_RESOLVABLE";
    public double speedRatio = Double.NaN;
    public String speedRatioBasis = "INTEGRAL_TIME";
    /** CHG-294: the model-based ratio's state and reason when the envelope carried one (null = no pair record yet). */
    public String speedRatioModelState, speedRatioModelReason;
    /**
     * R02 M1 (CHG-394, E19, T08 / T48): how the speed ratio was estimated - IDENTIFIED_MODEL / TI_PROXY / UNAVAILABLE - with
     * its evidence authority (CONFIRMING only for an identified model whose inner and outer models are VALIDATED;
     * PROVISIONAL for the Ti proxy and for CANDIDATE or unknown-quality models; NONE when unavailable), the model quality
     * (VALIDATED / CANDIDATE / UNKNOWN), the band policy and, when unavailable, why. Null = a record before R02.
     */
    public String speedEstimationMethod, speedEvidenceAuthority, speedModelQuality, speedThresholdPolicy, speedUnavailableReason;
    public boolean slaveLimited;
    public double slaveLimitedShare = Double.NaN;
    /**
     * CHG-275: the share of closed instants at a limit WHILE the master swings (cycles with a large output swing); that
     * limit time counts toward master tuning, not "slave limited". {@link #slaveLimited} reads only the rest.
     */
    public double slaveLimitedSwingShare = Double.NaN;
    /**
     * CHG-275: the master output's own cycle (s) when it swings - an ACF period inside the SLAVE's class band (the master
     * output is the slave set point) - and the share of closed instants it swings (>= {@link RoleDefaults#MASTER_SWING_MIN_PP}
     * peak to peak over one cycle). NaN = not computed (a record before CHG-275, or too few closed samples).
     */
    public double masterSwingPeriodS = Double.NaN, masterSwingShare = Double.NaN;
    /** CHG-275: the follow check over the closed instants the master does NOT swing (NaN: none or too few of them). */
    public double followOutsideCalmShare = Double.NaN;
    /**
     * R02 M2 (CHG-395, E02, T07): what the follow state rests on - SERVICE_ERROR (SP - PV against the band; no qualified
     * inner reference model, today's case) or MODEL_RESIDUAL (PV - predicted PV of a qualified inner reference-response
     * model; the service error stays in {@link #followOutsideShare}). Null = a record before R02.
     */
    public String followBasis;
    public double followModelResidualShare = Double.NaN;
    public double masterPeriodS = Double.NaN;
    public double slavePeriodS = Double.NaN;
    /** TRUE / FALSE / NOT_RESOLVABLE: the slave cycles while in AUT with a quiet SP (cause rule 4). */
    public String slaveCyclesAlone = "NOT_RESOLVABLE";
    /** MASTER / SLAVE / NOT_DECIDED. */
    public String whoLeads = "NOT_DECIDED";
    public double whoLeadsLagS = Double.NaN;
    /** VP_FOLLOWS / VP_NOT_FOLLOWING / NO_VP. */
    public String slaveVpState = "NO_VP";
    public double slaveVpMismatchShare = Double.NaN;
    /**
     * STICTION_QUALIFIED / SHAPE_FOUND / NO_SHAPE / NOT_EVALUATED (valve shape on the slave while it controls: closed or SP
     * quiet, CHG-274). R02 H6 (CHG-392): SHAPE_FOUND is a descriptive nonlinearity feature ("valve suspected") and never the
     * pair cause on its own; STICTION_QUALIFIED = the engine's stiction multi-evidence (shape with corners plus at least two
     * non-geometry evidences), which may support it.
     */
    public String slaveShapeState = "NOT_EVALUATED";
    public double masterBadShare, slaveBadShare;

    // ── cause (2.6) and counting (2.7) ────────────────────────────
    public boolean problemExists;
    public String cause = CauseRules.Cause.NO_PAIR_PROBLEM.name();
    public String causeLoopId;
    public String affectedLoopId;
    /** The one loop of the pair the problem is counted on; null when nothing is counted for the pair. */
    public String countedOnLoopId;
    public String causeReason = "";
    /**
     * R02 H1 / M3 (CHG-390, CHG-396): the evidence behind the cause. {@link #instrumentLoopIds}: every loop whose measurement
     * (or valve positioner) was not valid - each inhibits only the checks that use it ({@link #inhibitedChecks}); the
     * partner's finding that does not use the failed signal is kept as {@link #independentCause} (two faults stay two issues).
     * {@link #hypotheses}: every candidate the eligible evidence raised; {@link #unresolved}: a problem exists but no single
     * cause is identified (the cause then names the observation, or NOT_DECIDED). {@link #observations}: what was seen
     * (SLAVE_AT_LIMIT, SLAVE_NOT_FOLLOWING, VALVE_SUSPECTED, UPSTREAM_DEMAND_NOT_VALID, ...). Null arrays = a record before R02.
     */
    public String[] instrumentLoopIds;
    public String independentCause, independentCauseLoopId, independentCauseReason;
    public PairHypothesis[] hypotheses;
    public boolean unresolved;
    public String[] observations;
    public String[] inhibitedChecks;

    // ── R02 H9 (CHG-397): the eligible homogeneous time the pair dynamics used ──────────────────────────────────────
    /** Closed with valid inputs (s), the number of such segments, and the one segment the cycle / lag / shape checks used. */
    public double eligibleDurationS = Double.NaN, dynamicsSegmentS = Double.NaN;
    public int eligibleSegments;
    /** The excluded time by reason (parallel arrays: e.g. STATE_OPEN / SLAVE_INPUT_INVALID / DATA_GAP, seconds). */
    public String[] excludedReasons;
    public double[] excludedDurationsS;

    // ── this loop's view ──────────────────────────────────────────
    public String role;
    public String partnerLoopId;
    public double ownJudgedShare;
    /** WAITING_FOR_SLAVE / BYPASSED / NOT_CONTROLLING; null = judged (or its own mode decides). */
    public String ownExclusion;
    public int ownMaskedSamples;
    public double ownMaskedGoodErrorPct = Double.NaN;
    public double ownMaskedMae = Double.NaN;
    /** Set by the counting step on an affected loop: the diagnosis its own window gave. */
    public String ownDiagnosis;

    // ── CHG-348 (Phase 4, item 4.4): the state as runs, for Replay / Window Inspector (null on a pre-Phase-4 record) ──
    public long[] stateSegFrom, stateSegTo;
    public String[] stateSegState;
    public boolean stateSegTruncated;

    public PairAssessment() {
    }

    public boolean isMaster() {
        return "MASTER".equals(role);
    }

    public void write(ObjectNode o) {
        o.put("method_id", methodId);
        o.put("structure_id", structureId);
        o.put("role", role);
        o.put("partner_loop_id", partnerLoopId);
        o.put("master_loop_id", masterLoopId);
        o.put("slave_loop_id", slaveLoopId);
        o.put("samples", samples);
        o.put("dominant_state", dominantState);
        ObjectNode s = o.putObject("state_shares");
        s.put("CLOSED", closedShare);
        s.put("MASTER_MANUAL", masterManualShare);
        s.put("MASTER_NOT_CONTROLLING", masterNotControllingShare);
        s.put("OPEN", openShare);
        s.put("OPEN_SLAVE_MANUAL", openSlaveManualShare);
        s.put("PRIMARY_DIRECT", primaryDirectShare);
        s.put("SLAVE_NOT_CONTROLLING", slaveNotControllingShare);
        s.put("UNKNOWN", unknownShare);
        if (unmappedModes != null) s.put("SUPERVISORY_SP", supervisorySpShare);   // R02 H5 (a pre-R02 record: absent)
        o.put("unexpected_master_mode_share", unexpectedMasterModeShare);
        o.put("sp_quiet_share", spQuietShare);
        num(o, "slave_valve_mask_share", slaveValveMaskShare);
        o.put("link_state", linkState);
        num(o, "link_mismatch_share", linkMismatchShare);
        o.put("follow_state", followState);
        num(o, "follow_outside_share", followOutsideShare);
        num(o, "follow_lag_s", followLagS);
        o.put("speed_ratio_state", speedRatioState);
        num(o, "speed_ratio", speedRatio);
        o.put("speed_ratio_basis", speedRatioBasis);
        if (speedRatioModelState != null) {                       // CHG-294: only once a pair record exists
            o.put("speed_ratio_model_state", speedRatioModelState);
            o.put("speed_ratio_model_reason", speedRatioModelReason);
        }
        o.put("slave_limited", slaveLimited);
        num(o, "slave_limited_share", slaveLimitedShare);
        num(o, "slave_limited_swing_share", slaveLimitedSwingShare);
        num(o, "master_swing_period_s", masterSwingPeriodS);
        num(o, "master_swing_share", masterSwingShare);
        num(o, "follow_outside_calm_share", followOutsideCalmShare);
        num(o, "master_period_s", masterPeriodS);
        num(o, "slave_period_s", slavePeriodS);
        o.put("slave_cycles_alone", slaveCyclesAlone);
        o.put("who_leads", whoLeads);
        num(o, "who_leads_lag_s", whoLeadsLagS);
        o.put("slave_vp_state", slaveVpState);
        num(o, "slave_vp_mismatch_share", slaveVpMismatchShare);
        o.put("slave_shape_state", slaveShapeState);
        o.put("master_bad_share", masterBadShare);
        o.put("slave_bad_share", slaveBadShare);
        o.put("problem_exists", problemExists);
        o.put("cause", cause);
        o.put("cause_loop_id", causeLoopId);
        o.put("affected_loop_id", affectedLoopId);
        o.put("counted_on_loop_id", countedOnLoopId);
        o.put("cause_reason", causeReason);
        o.put("own_judged_share", ownJudgedShare);
        o.put("own_exclusion", ownExclusion);
        o.put("own_masked_samples", ownMaskedSamples);
        num(o, "own_masked_good_error_pct", ownMaskedGoodErrorPct);
        num(o, "own_masked_mae", ownMaskedMae);
        if (ownDiagnosis != null) o.put("own_diagnosis", ownDiagnosis);
        PairStateSegments.write(this, o);                        // CHG-348
        PairFindingsJson.write(this, o);                         // R02 (CHG-390..398)
    }

    /** The JSON of {@link #write}; null when the node is absent (a record from a jar without Phase 2). */
    public static PairAssessment read(JsonNode n) {
        if (n == null || !n.isObject()) return null;
        PairAssessment p = new PairAssessment();
        p.methodId = n.path("method_id").asText(METHOD_ID);
        p.structureId = text(n, "structure_id");
        p.role = text(n, "role");
        p.partnerLoopId = text(n, "partner_loop_id");
        p.masterLoopId = text(n, "master_loop_id");
        p.slaveLoopId = text(n, "slave_loop_id");
        p.samples = n.path("samples").asInt(0);
        p.dominantState = n.path("dominant_state").asText(CascadeState.UNKNOWN.name());
        JsonNode s = n.path("state_shares");
        p.closedShare = s.path("CLOSED").asDouble(0);
        p.masterManualShare = s.path("MASTER_MANUAL").asDouble(0);
        p.masterNotControllingShare = s.path("MASTER_NOT_CONTROLLING").asDouble(0);
        p.openShare = s.path("OPEN").asDouble(0);
        p.openSlaveManualShare = s.path("OPEN_SLAVE_MANUAL").asDouble(0);
        p.primaryDirectShare = s.path("PRIMARY_DIRECT").asDouble(0);
        p.slaveNotControllingShare = s.path("SLAVE_NOT_CONTROLLING").asDouble(0);
        p.unknownShare = s.path("UNKNOWN").asDouble(0);
        p.unexpectedMasterModeShare = n.path("unexpected_master_mode_share").asDouble(0);
        p.spQuietShare = n.path("sp_quiet_share").asDouble(0);
        p.slaveValveMaskShare = num(n, "slave_valve_mask_share");
        p.linkState = n.path("link_state").asText("NOT_RESOLVABLE");
        p.linkMismatchShare = num(n, "link_mismatch_share");
        p.followState = n.path("follow_state").asText("NOT_RESOLVABLE");
        p.followOutsideShare = num(n, "follow_outside_share");
        p.followLagS = num(n, "follow_lag_s");
        p.speedRatioState = n.path("speed_ratio_state").asText("NOT_RESOLVABLE");
        p.speedRatio = num(n, "speed_ratio");
        p.speedRatioBasis = n.path("speed_ratio_basis").asText("INTEGRAL_TIME");
        if (n.path("speed_ratio_model_state").isTextual()) {
            p.speedRatioModelState = n.path("speed_ratio_model_state").asText();
            p.speedRatioModelReason = n.path("speed_ratio_model_reason").isTextual() ? n.path("speed_ratio_model_reason").asText() : null;
        }
        p.slaveLimited = n.path("slave_limited").asBoolean(false);
        p.slaveLimitedShare = num(n, "slave_limited_share");
        p.slaveLimitedSwingShare = num(n, "slave_limited_swing_share");
        p.masterSwingPeriodS = num(n, "master_swing_period_s");
        p.masterSwingShare = num(n, "master_swing_share");
        p.followOutsideCalmShare = num(n, "follow_outside_calm_share");
        p.masterPeriodS = num(n, "master_period_s");
        p.slavePeriodS = num(n, "slave_period_s");
        p.slaveCyclesAlone = n.path("slave_cycles_alone").asText("NOT_RESOLVABLE");
        p.whoLeads = n.path("who_leads").asText("NOT_DECIDED");
        p.whoLeadsLagS = num(n, "who_leads_lag_s");
        p.slaveVpState = n.path("slave_vp_state").asText("NO_VP");
        p.slaveVpMismatchShare = num(n, "slave_vp_mismatch_share");
        p.slaveShapeState = n.path("slave_shape_state").asText("NOT_EVALUATED");
        p.masterBadShare = n.path("master_bad_share").asDouble(0);
        p.slaveBadShare = n.path("slave_bad_share").asDouble(0);
        p.problemExists = n.path("problem_exists").asBoolean(false);
        p.cause = n.path("cause").asText(CauseRules.Cause.NO_PAIR_PROBLEM.name());
        p.causeLoopId = text(n, "cause_loop_id");
        p.affectedLoopId = text(n, "affected_loop_id");
        p.countedOnLoopId = text(n, "counted_on_loop_id");
        p.causeReason = n.path("cause_reason").asText("");
        p.ownJudgedShare = n.path("own_judged_share").asDouble(0);
        p.ownExclusion = text(n, "own_exclusion");
        p.ownMaskedSamples = n.path("own_masked_samples").asInt(0);
        p.ownMaskedGoodErrorPct = num(n, "own_masked_good_error_pct");
        p.ownMaskedMae = num(n, "own_masked_mae");
        p.ownDiagnosis = text(n, "own_diagnosis");
        PairStateSegments.read(n, p);                            // CHG-348
        p.supervisorySpShare = s.path("SUPERVISORY_SP").asDouble(0);
        PairFindingsJson.read(n, p);                             // R02 (CHG-390..398)
        return p;
    }

    private static void num(ObjectNode o, String k, double v) {
        if (Double.isFinite(v)) o.put(k, v); else o.putNull(k);
    }

    private static double num(JsonNode n, String k) {
        JsonNode v = n.get(k);
        return v != null && v.isNumber() ? v.asDouble() : Double.NaN;
    }

    private static String text(JsonNode n, String k) {
        JsonNode v = n.get(k);
        return v == null || v.isNull() ? null : v.asText();
    }
}
