package com.ams.flink.cplm.structure;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.annotation.JsonInclude;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.DeserializationFeature;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.PropertyNamingStrategies;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.List;

/**
 * CHG-360..CHG-363 (loop types Phase 5): one window of a loop in a ratio, split range, override or feedforward structure -
 * what its member signals showed and which checks may count. Built by {@link TypeEvaluator} in the Long job (live and
 * bounded), carried on the long result and the fused verdict as JSON {@code structure} (absent for every other loop), read
 * by {@link TypeVerdict} in fusion. Null fields are left out of the JSON. Not Flink state.
 */
@JsonInclude(JsonInclude.Include.NON_NULL)
public class TypeAssessment {
    public static final String METHOD_ID = "structure-type/v1";
    private static final ObjectMapper MAPPER = new ObjectMapper()
            .setPropertyNamingStrategy(PropertyNamingStrategies.SNAKE_CASE)
            .configure(DeserializationFeature.FAIL_ON_UNKNOWN_PROPERTIES, false);

    public String methodId = METHOD_ID;
    /** RATIO / SPLIT_RANGE / OVERRIDE / FEEDFORWARD. */
    public String kind;
    public String structureId;
    /** This loop's role: RATIO_SLAVE / MASTER (split-range controller) / CANDIDATE / SLAVE (feedforward controlled loop). */
    public String role;
    public List<String> partnerLoopIds = new ArrayList<>();
    public int samples;
    /** OK, PARTIAL (some samples lack it), MISSING (no member signal or setting this window), NOT_CONFIGURED (settings missing). */
    public String signalState;
    /** Share of the window's samples with the member signals the rules need. */
    public Double signalShare;
    /** The share of the window this loop is judged by its role (1 when the role never excludes). */
    public Double ownJudgedShare;
    /** Set when the role does not let the loop be judged this window (e.g. NOT_SELECTED). */
    public String ownExclusion;
    /** Per-sample re-judged control error (ratio above low wild flow, override while selected). */
    public Integer ownMaskedSamples;
    public Double ownMaskedGoodErrorPct;
    /** Notes for the reader (never a block): e.g. RATIO_ERROR_HIGH, SPLIT_POINT_CYCLING. */
    public List<String> flags = new ArrayList<>();
    /** A per-type finding the engine names (split range: a valve that does not follow); null = none. */
    public String finding;
    public String findingValve;
    public String reason;
    /**
     * R02 section 3 (CHG-408, item M8): INSUFFICIENT_STRUCTURE_CONTEXT when the member signals or settings this structure needs
     * did not arrive (no structure claim; the loop's local measurements stay as they are); null otherwise.
     */
    public String contextStatus;
    /** R02 section 3 (M8): every further structure this loop belongs to along its command path, each judged; null when none. */
    public List<TypeAssessment> others;

    // ── ratio ───────────────────────────────────────────────────────────────
    public String wildFlowSource, ratioSource, ratioErrorState, ratioLinkState, followState;
    public Double ratioSetting, lowWildFlowLimit, lowWildFlowShare, activeShare, ratioErrorMedianPct, ratioErrorOutsideShare,
            ratioLinkMismatchShare, followOutsideShare, spQuietShare;
    /**
     * R02 section 9 (CHG-403, item M4): DECLARED when the ratio basis and bias are declared, else NOT_DECLARED (D07 pending:
     * no ratio-error or route claim, the local tracking error still counts). The conversion factor applied to the wild flow,
     * where the "very low" limit came from (DECLARED / SPAN / WINDOW_MAX), and the three separate checks: route residual
     * (working SP - expected SP), tracking error (working SP - PV), achieved ratio; the declared SP limit's active share and
     * the shortfall against the unconstrained demand.
     */
    public String basisState, ratioBasis, lowWildFlowSource;
    public Double ratioBias, conversionFactor, reverseFlowShare, expectedSpMean, routeResidualMean, trackingErrorMean,
            achievedRatioMedian, limitActiveShare, limitShortfallMean;

    // ── split range ─────────────────────────────────────────────────────────
    public Double sideAShare, sideBShare, atSplitShare, crossingsPerHour;
    /** A or B when one side held the window (the whole-output shape check then belongs to that valve); null otherwise. */
    public String dominantSide;
    public List<Valve> valves;
    /**
     * R02 section 10 (CHG-404, item M10): OVERLAP share (two or more valves commanded open - its own regime, no single-valve
     * attribution), the parent output's travel, the share where a bypassed valve was demanded while the available ones could
     * give no more (a real capacity limit at the transition), and the valve the controller's own VP measures (null = not
     * confirmed, D06).
     */
    public Double overlapShare, parentTravelPp, capacityLimitedShare;
    public String vpBranch;

    // ── override ────────────────────────────────────────────────────────────
    public Double selectedShare, notSelectedShare, selectedUnknownShare;
    public String selector;
    /**
     * R02 section 11 (CHG-405 / CHG-409, items H7 + L4): selector switches, their rate and dwell; the shared actuator judged
     * once, on {@code actuatorOwnerLoopId} (the first candidate by loop id), on its command-position residual against the
     * applied selected command whichever controller is selected; an unselected candidate's invalid PV share (a readiness issue).
     */
    public Integer selectorSwitches;
    public Double switchesPerHour, minDwellS, meanDwellS, actuatorResidualMeanPp, actuatorMismatchShare, unselectedPvInvalidShare;
    public String actuatorOwnerLoopId, appliedCommandSource, actuatorState;

    // ── feedforward ─────────────────────────────────────────────────────────
    public Double ffQuietShare, ffExplainedShare, feedbackEffortFactor, ffOnShare;
    /**
     * R02 sections 8 + 12.4 (CHG-406, item M11): the share with the output clipped at a limit (left out of the feedback
     * decomposition: the applied output minus FF is not the pre-limit feedback), the total output travel and the feedback
     * part's travel (separate metrics), the share where the FF input was invalid while the feedforward was on.
     */
    public Double clippedShare, opTravelPp, feedbackTravelPp, ffInvalidShare;

    /** One split-range valve's figures, on the samples on its side of the split. */
    @JsonInclude(JsonInclude.Include.NON_NULL)
    public static class Valve {
        public String valve;
        /** OWN_VP, VP_B, MEMBER_LOOP or NONE. */
        public String positionSource;
        public String memberLoopId;
        public Double activeShare, mismatchShare, saturatedShare, closedByOtherSideShare, travelPp;
        /**
         * VP_FOLLOWS / VP_NOT_FOLLOWING / STUCK / NO_VP / NOT_RESOLVABLE; R02: FEEDBACK_FAULT (the position feedback is not
         * valid - its quality / age, or a failed positioner: a fault of its own, never stiction), UNAVAILABLE (declared
         * bypassed), NO_BRANCH_CONFIRMED (the controller's VP is not confirmed to this valve).
         */
        public String state;
        /** R02: the valve's demanded travel from its own command (pp), whether it is available, the share of its active samples
         * whose position was present but not usable, the positioner's health at fusion (VALID / INVALID / UNKNOWN). */
        public Double demandedTravelPp, feedbackInvalidShare;
        public Boolean available;
        public String positionerHealth, feedbackFault;

        public Valve() {
        }
    }

    public TypeAssessment() {
    }

    public void flag(String f) {
        if (!flags.contains(f)) flags.add(f);
    }

    public boolean judgedOnlyPartly() {
        return ownJudgedShare != null && ownJudgedShare < 1.0;
    }

    public void write(ObjectNode out) {
        out.setAll((ObjectNode) MAPPER.valueToTree(this));
    }

    public static TypeAssessment read(JsonNode n) {
        if (n == null || !n.isObject()) return null;
        try {
            return MAPPER.treeToValue(n, TypeAssessment.class);
        } catch (Exception e) {
            return null;
        }
    }
}
