package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * R02 M1 (CHG-394, SME review R02 section 6, E19, T08 / T48): what a cascade speed ratio rests on, and how much it may
 * decide. Equal integral times do not mean equal response speeds (E19: same Ti, a fivefold difference in reference-response
 * T95), so the integral-time ratio is a provisional proxy, never the identified response.
 *
 * <ul>
 *   <li><b>Method</b>: {@link #IDENTIFIED_MODEL} (the Response job's two identified models, on the envelope),
 *       {@link #TI_PROXY} (master Ti / slave Ti, CENTUM I on the samples) or {@link #UNAVAILABLE}.</li>
 *   <li><b>Evidence authority</b>: {@link #CONFIRMING} only for an identified model whose inner and outer models are both
 *       VALIDATED; {@link #PROVISIONAL} for the Ti proxy and for CANDIDATE or unknown-quality models (advisory only: never
 *       the cause TOO_CLOSE_IN_SPEED); {@link #NONE} when unavailable.</li>
 *   <li><b>Ti proxy unavailable, not a fault</b>: a missing or zero Ti (a P-only controller is a valid design), a disabled
 *       integral (Ti at or above {@link #TI_DISABLED_MIN_S}, CENTUM's "no integral action" end) or an ambiguous unit (Ti
 *       moving by {@link #TI_UNIT_JUMP} times or more inside the window: a seconds / minutes switch cannot be told from a
 *       retune) give UNAVAILABLE with the reason.</li>
 *   <li><b>Bands, explicit boundaries</b> (the 3 / 4 / 10 engineering choice R02 accepted, policy {@link #POLICY}):
 *       POOR when ratio &le; 3.0; ACCEPTABLE when 3.0 &lt; ratio &lt; 4.0 (the interval between 3 and 4: neither poor nor
 *       good, no cause); GOOD when ratio &ge; 4.0; 10.0 or more is the preferred design. The same value gets the same band
 *       under both methods - only its authority differs.</li>
 * </ul>
 */
public final class SpeedEvidence {
    public static final String IDENTIFIED_MODEL = "IDENTIFIED_MODEL", TI_PROXY = "TI_PROXY", UNAVAILABLE = "UNAVAILABLE";
    public static final String CONFIRMING = "CONFIRMING", PROVISIONAL = "PROVISIONAL", NONE = "NONE";
    public static final String POLICY = "speed-bands/v1: POOR <= 3.0 < ACCEPTABLE < 4.0 <= GOOD; >= 10.0 preferred";
    /** CENTUM's integral time range ends at 10000 s; at that end the integral action is off. */
    public static final double TI_DISABLED_MIN_S = 10000.0;
    /** A loop's Ti moving by this factor or more inside one window reads as a unit change, not a retune. */
    public static final double TI_UNIT_JUMP = 50.0;

    private SpeedEvidence() {
    }

    /** The band of a ratio under {@link #POLICY}; NOT_RESOLVABLE for a missing or non-positive ratio. */
    public static String band(double ratio) {
        if (!(ratio > 0) || !Double.isFinite(ratio)) return "NOT_RESOLVABLE";
        if (ratio <= RoleDefaults.SPEED_RATIO_POOR_MAX) return "POOR";
        if (ratio < RoleDefaults.SPEED_RATIO_GOOD) return "ACCEPTABLE";
        return "GOOD";
    }

    public static boolean preferred(double ratio) {
        return ratio >= RoleDefaults.SPEED_RATIO_PREFERRED;
    }

    /** VALIDATED when both models are VALIDATED, CANDIDATE when either is a candidate, UNKNOWN when not stated. */
    public static String modelQuality(String innerState, String outerState) {
        if ("VALIDATED".equals(innerState) && "VALIDATED".equals(outerState)) return "VALIDATED";
        if ("CANDIDATE".equals(innerState) || "CANDIDATE".equals(outerState)) return "CANDIDATE";
        return "UNKNOWN";
    }

    /** Fills the method fields of an identified-model ratio. */
    static void model(PairAssessment a, double ratio, String innerState, String outerState) {
        a.speedRatio = ratio;
        a.speedRatioState = band(ratio);
        a.speedRatioBasis = "MODEL";
        a.speedEstimationMethod = IDENTIFIED_MODEL;
        a.speedModelQuality = modelQuality(innerState, outerState);
        a.speedEvidenceAuthority = "VALIDATED".equals(a.speedModelQuality) ? CONFIRMING : PROVISIONAL;
        a.speedThresholdPolicy = POLICY;
        a.speedUnavailableReason = null;
    }

    /** UNAVAILABLE with the reason (no ratio, no authority; never a fault). */
    static void unavailable(PairAssessment a, String reason) {
        a.speedThresholdPolicy = POLICY;
        a.speedModelQuality = null;
        a.speedEstimationMethod = UNAVAILABLE;
        a.speedEvidenceAuthority = NONE;
        a.speedUnavailableReason = reason;
    }

    /** Fills the method fields of the Ti proxy from each loop's integral times (UNAVAILABLE with the reason when unusable). */
    static void tiProxy(PairAssessment a, List<CplmNormalizedSample> master, List<CplmNormalizedSample> slave) {
        a.speedThresholdPolicy = POLICY;
        a.speedModelQuality = null;
        String why = unusable(master, "MASTER");
        if (why == null) why = unusable(slave, "SLAVE");
        if (why != null) {
            unavailable(a, why);
            return;
        }
        a.speedRatio = median(master) / median(slave);
        a.speedRatioState = band(a.speedRatio);
        a.speedEstimationMethod = TI_PROXY;
        a.speedEvidenceAuthority = PROVISIONAL;
        a.speedUnavailableReason = null;
    }

    /** Why a loop's integral times cannot make a proxy (TI_MISSING_OR_ZERO / TI_DISABLED / TI_UNIT_AMBIGUOUS); null = usable. */
    static String unusable(List<CplmNormalizedSample> s, String who) {
        List<Double> v = values(s);
        if (v.isEmpty()) return who + "_TI_MISSING_OR_ZERO";
        double med = v.get(v.size() / 2);
        if (med >= TI_DISABLED_MIN_S) return who + "_TI_DISABLED";
        if (v.get(v.size() - 1) / v.get(0) >= TI_UNIT_JUMP) return who + "_TI_UNIT_AMBIGUOUS";
        return null;
    }

    static double median(List<CplmNormalizedSample> s) {
        List<Double> v = values(s);
        return v.isEmpty() ? Double.NaN : v.get(v.size() / 2);
    }

    /** The finite, positive integral times, sorted. */
    private static List<Double> values(List<CplmNormalizedSample> s) {
        List<Double> v = new ArrayList<>();
        for (CplmNormalizedSample x : s) if (x.i != null && x.i > 0 && Double.isFinite(x.i)) v.add(x.i);
        Collections.sort(v);
        return v;
    }

    /** True when the ratio may confirm the cause TOO_CLOSE_IN_SPEED (an identified, validated model). */
    public static boolean confirms(PairAssessment a) {
        return CONFIRMING.equals(a.speedEvidenceAuthority);
    }
}
