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

    // ── ratio ───────────────────────────────────────────────────────────────
    public String wildFlowSource, ratioSource, ratioErrorState, ratioLinkState, followState;
    public Double ratioSetting, lowWildFlowLimit, lowWildFlowShare, activeShare, ratioErrorMedianPct, ratioErrorOutsideShare,
            ratioLinkMismatchShare, followOutsideShare, spQuietShare;

    // ── split range ─────────────────────────────────────────────────────────
    public Double sideAShare, sideBShare, atSplitShare, crossingsPerHour;
    /** A or B when one side held the window (the whole-output shape check then belongs to that valve); null otherwise. */
    public String dominantSide;
    public List<Valve> valves;

    // ── override ────────────────────────────────────────────────────────────
    public Double selectedShare, notSelectedShare, selectedUnknownShare;
    public String selector;

    // ── feedforward ─────────────────────────────────────────────────────────
    public Double ffQuietShare, ffExplainedShare, feedbackEffortFactor, ffOnShare;

    /** One split-range valve's figures, on the samples on its side of the split. */
    @JsonInclude(JsonInclude.Include.NON_NULL)
    public static class Valve {
        public String valve;
        /** OWN_VP, VP_B, MEMBER_LOOP or NONE. */
        public String positionSource;
        public String memberLoopId;
        public Double activeShare, mismatchShare, saturatedShare, closedByOtherSideShare, travelPp;
        /** VP_FOLLOWS / VP_NOT_FOLLOWING / STUCK / NO_VP / NOT_RESOLVABLE. */
        public String state;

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
