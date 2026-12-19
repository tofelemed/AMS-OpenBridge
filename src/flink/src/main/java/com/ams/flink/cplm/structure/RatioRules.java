package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Map;

/**
 * CHG-360 (loop types Phase 5, item 5.2) with R02 section 9 (CHG-403, item M4): a ratio slave's window. Its SP comes from the
 * ratio block, so a moving SP is not an operator change (SP checks off). Three separate checks (R02 9):
 *
 * <pre>
 *   raw demand  = ratio x conversion x wild flow + bias          (E03: 0.2 x 100 + 5 = 25; E04: 0.1 x 10 x 1000/800 = 1.25)
 *   expected SP = raw demand within the declared SP limits         (E05: 50, or 40 with an active limit of 40)
 *   route residual = working SP - expected SP                     (E05: 40 - 50 = -10, or 0 with the limit)
 *   tracking error = working SP - PV                               (local; kept whatever the wild flow does)
 *   achieved ratio = (PV - bias) / (conversion x wild flow)        (only while the declared limit is not active)
 * </pre>
 *
 * <ul>
 *   <li>wild flow: the WILD_FLOW member loop's PV (fanned out to this loop), else the member signal {@code wild_flow};</li>
 *   <li>ratio: the member signal {@code ratio_sp}, else the structure setting {@code ratio};</li>
 *   <li>conversion: {@code ratioConversion}, else wild / controlled density, else 1;</li>
 *   <li>basis and bias not both declared (D07 pending): NOT_DECLARED - no ratio-error or route claim, no figures that need
 *       the basis; the tracking error still counts;</li>
 *   <li>"very low" wild flow: {@code ratioLowWildFlow} (DECLARED), else 5 % of the wild flow span (SPAN), else 5 % of the
 *       window's highest (WINDOW_MAX); below it, or a negative wild flow unless {@code reverseFlow} = ALLOW, the ratio is not
 *       evaluated: a window with nothing above it is RATIO_NOT_EVALUABLE_LOW_WILD_FLOW (never a ratio error, never OK);</li>
 *   <li>judged samples: slave in CAS / RCAS (its normal mode), wild flow and ratio known, PV GOOD.</li>
 * </ul>
 */
public final class RatioRules {

    public static final String NOT_DECLARED = "NOT_DECLARED";
    public static final String LOW_WILD_FLOW = "RATIO_NOT_EVALUABLE_LOW_WILD_FLOW";
    public static final String REVERSE_FLOW = "RATIO_NOT_EVALUABLE_REVERSE_FLOW";

    private RatioRules() {
    }

    /** The conversion of the measured wild flow into controlled-flow units per unit ratio. */
    static double conversion(CplmLoopStructure.Membership m) {
        if (m.ratioConversion != null) return m.ratioConversion;
        if (m.wildDensity != null && m.controlledDensity != null) return m.wildDensity / m.controlledDensity;
        return 1.0;
    }

    /** {raw demand, expected working SP} for one sample (the declared limits applied to the raw demand). */
    public static double[] expectedSp(CplmLoopStructure.Membership m, double ratio, double wild) {
        double raw = ratio * conversion(m) * wild + (m.ratioBias == null ? 0.0 : m.ratioBias);
        double sp = raw;
        if (m.ratioSpHigh != null) sp = Math.min(sp, m.ratioSpHigh);
        if (m.ratioSpLow != null) sp = Math.max(sp, m.ratioSpLow);
        return new double[]{raw, sp};
    }

    static TypeAssessment evaluate(String loopId, CplmLoopStructure.Membership m, List<CplmNormalizedSample> own,
                                   Map<String, List<CplmNormalizedSample>> peersById, double goodErrorBand) {
        TypeAssessment a = TypeEvaluator.base(m, own);
        String wildLoop = TypeEvaluator.partner(m, "WILD_FLOW");
        List<CplmNormalizedSample> wild = wildLoop == null || peersById == null
                ? Collections.emptyList() : MemberSignals.sorted(peersById.get(wildLoop));
        int n = own.size();
        Double[] wf = new Double[n];
        Double[] r = new Double[n];
        boolean fromPartner = false, fromSignal = false, ratioSignal = false;
        double maxWild = 0;
        for (int i = 0; i < n; i++) {
            CplmNormalizedSample s = own.get(i);
            Double w = wild.isEmpty() ? null : MemberSignals.partnerPv(wild, s.eventTsMs);
            if (w != null) fromPartner = true;
            else if ((w = MemberSignals.value(s, MemberSignals.WILD_FLOW)) != null) fromSignal = true;
            wf[i] = w;
            if (w != null) maxWild = Math.max(maxWild, Math.abs(w));
            Double rs = MemberSignals.value(s, MemberSignals.RATIO_SP);
            if (rs != null && rs > 0) ratioSignal = true;
            else rs = m.ratio;
            r[i] = rs;
        }
        a.wildFlowSource = fromPartner ? "PARTNER_LOOP" : fromSignal ? "SIGNAL" : "NONE";
        a.ratioSource = ratioSignal ? "SIGNAL" : m.ratio != null ? "SETTING" : "NONE";
        a.ratioSetting = m.ratio;
        a.lowWildFlowLimit = lowLimit(m, maxWild);
        a.lowWildFlowSource = m.ratioLowWildFlow != null ? "DECLARED" : spanKnown(m) ? "SPAN" : "WINDOW_MAX";
        boolean declared = m.ratioBasis != null && m.ratioBias != null;
        boolean allowReverse = "ALLOW".equals(m.reverseFlow);
        a.basisState = declared ? "DECLARED" : NOT_DECLARED;
        a.ratioBasis = m.ratioBasis;
        a.ratioBias = m.ratioBias;
        if (declared) a.conversionFactor = conversion(m);
        double span = m.slaveSpLow != null && m.slaveSpHigh != null ? m.slaveSpHigh - m.slaveSpLow : Double.NaN;

        int active = 0, low = 0, reverse = 0, judged = 0, withSignals = 0, ratioOut = 0, ratioJudged = 0, linkOut = 0;
        int followed = 0, followOut = 0, good = 0, limited = 0;
        double residual = 0, tracking = 0, expectedSum = 0, shortfall = 0;
        List<Double> errors = new ArrayList<>(), achieved = new ArrayList<>();
        for (int i = 0; i < n; i++) {
            CplmNormalizedSample s = own.get(i);
            if (wf[i] != null && r[i] != null) withSignals++;
            if (!NormalMode.in("CAS", s.mode)) continue;
            active++;
            if (!s.isGoodQuality()) continue;
            followed++;                                             // the tracking error is local: every active GOOD sample
            tracking += s.sp - s.pv;
            double followTol = (Double.isFinite(span) && span > 0 ? span : Math.max(Math.abs(s.sp), 1e-9))
                    * RoleDefaults.FOLLOW_BAND_PCT_OF_SPAN / 100.0;
            if (Math.abs(s.sp - s.pv) > followTol) followOut++;
            if (wf[i] == null || r[i] == null) continue;
            if (wf[i] < 0 && !allowReverse) { reverse++; continue; }
            if (Math.abs(wf[i]) < a.lowWildFlowLimit) { low++; continue; }
            judged++;
            if (Math.abs(s.sp - s.pv) <= goodErrorBand) good++;
            if (!declared) continue;                                // D07 pending: no basis claim
            double[] e = expectedSp(m, r[i], wf[i]);
            expectedSum += e[1];
            residual += s.sp - e[1];
            double linkTol = (Double.isFinite(span) && span > 0 ? span : Math.max(Math.abs(e[1]), 1e-9))
                    * RoleDefaults.LINK_TOLERANCE_PCT_OF_SPAN / 100.0;
            if (Math.abs(s.sp - e[1]) > linkTol) linkOut++;
            if (Math.abs(e[1] - e[0]) > 1e-9) {                     // the declared limit is active: intended, not a ratio error
                limited++;
                shortfall += e[1] - e[0];
                continue;
            }
            double ach = (s.pv - m.ratioBias) / (conversion(m) * wf[i]);
            achieved.add(ach);
            double err = Math.abs(ach - r[i]) / r[i] * 100.0;
            errors.add(err);
            ratioJudged++;
            if (err > TypeDefaults.RATIO_ERROR_BAND_PCT) ratioOut++;
        }
        a.signalShare = n == 0 ? 0.0 : (double) withSignals / n;
        a.signalState = TypeEvaluator.signalState(a.signalShare);
        a.activeShare = n == 0 ? 0.0 : (double) active / n;
        a.lowWildFlowShare = n == 0 ? 0.0 : (double) low / n;
        if (reverse > 0) a.reverseFlowShare = (double) reverse / n;
        a.ownJudgedShare = 1.0;
        a.ownMaskedSamples = judged;
        if (judged > 0) a.ownMaskedGoodErrorPct = (double) good / judged;
        boolean enough = judged >= RoleDefaults.MIN_PAIR_SAMPLES;
        if (followed >= RoleDefaults.MIN_PAIR_SAMPLES) {
            a.followOutsideShare = (double) followOut / followed;
            a.trackingErrorMean = tracking / followed;
        }
        a.followState = a.followOutsideShare == null ? "NOT_RESOLVABLE"
                : a.followOutsideShare > RoleDefaults.FOLLOW_OUTSIDE_MAX_SHARE ? "NOT_FOLLOWING" : "FOLLOWS";
        if (declared && enough) {
            a.expectedSpMean = expectedSum / judged;
            a.routeResidualMean = residual / judged;
            a.ratioLinkMismatchShare = (double) linkOut / judged;
            a.limitActiveShare = (double) limited / judged;
            if (limited > 0) a.limitShortfallMean = shortfall / limited;
            if (ratioJudged > 0) {
                Collections.sort(errors);
                Collections.sort(achieved);
                a.ratioErrorMedianPct = errors.get(errors.size() / 2);
                a.achievedRatioMedian = achieved.get(achieved.size() / 2);
                a.ratioErrorOutsideShare = (double) ratioOut / ratioJudged;
            }
        }
        String notEvaluable = reverse > low ? REVERSE_FLOW : LOW_WILD_FLOW;
        a.ratioErrorState = !declared ? NOT_DECLARED
                : !enough ? (low + reverse > 0 ? notEvaluable : "NOT_RESOLVABLE")
                : a.ratioErrorOutsideShare == null ? "NOT_RESOLVABLE"          // the limit was active throughout
                : a.ratioErrorOutsideShare > TypeDefaults.RATIO_ERROR_MAX_SHARE ? "HIGH" : "OK";
        a.ratioLinkState = !declared ? NOT_DECLARED
                : !enough ? (low + reverse > 0 ? notEvaluable : "NOT_RESOLVABLE")
                : a.ratioLinkMismatchShare > RoleDefaults.LINK_MISMATCH_MAX_SHARE ? "CHECK_RATIO_LINK" : "OK";
        a.spQuietShare = TypeEvaluator.quietShare(own, s -> s.sp, Double.isFinite(span) && span > 0 ? span : Double.NaN,
                RoleDefaults.SP_QUIET_BAND_PCT_OF_SPAN, RoleDefaults.SP_QUIET_HOLD_S);
        if ("HIGH".equals(a.ratioErrorState)) a.flag("RATIO_ERROR_HIGH");
        if ("CHECK_RATIO_LINK".equals(a.ratioLinkState)) a.flag("RATIO_CHECK_LINK");
        if (a.lowWildFlowShare >= 1.0 - RoleDefaults.ROLE_JUDGED_MIN_SHARE) a.flag("RATIO_LOW_WILD_FLOW");
        if (reverse > 0) a.flag("RATIO_REVERSE_WILD_FLOW");
        if (!declared) a.flag("RATIO_BASIS_NOT_DECLARED");
        if (a.limitActiveShare != null && a.limitActiveShare > 0) a.flag("RATIO_LIMIT_ACTIVE");
        if ("NONE".equals(a.wildFlowSource) || "NONE".equals(a.ratioSource)) a.reason = "WILD_FLOW_OR_RATIO_MISSING";
        return a;
    }

    private static boolean spanKnown(CplmLoopStructure.Membership m) {
        return m.wildFlowLow != null && m.wildFlowHigh != null && m.wildFlowHigh > m.wildFlowLow;
    }

    /** The "very low wild flow" limit in the wild flow's engineering unit. */
    static double lowLimit(CplmLoopStructure.Membership m, double maxWild) {
        if (m.ratioLowWildFlow != null) return m.ratioLowWildFlow;
        if (spanKnown(m)) {
            return m.wildFlowLow + (m.wildFlowHigh - m.wildFlowLow) * TypeDefaults.RATIO_LOW_WILD_FLOW_PCT_OF_SPAN / 100.0;
        }
        return maxWild * TypeDefaults.RATIO_LOW_WILD_FLOW_SHARE_OF_MAX;
    }
}
