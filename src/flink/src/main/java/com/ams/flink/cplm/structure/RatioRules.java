package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Map;

/**
 * CHG-360 (loop types Phase 5, item 5.2): a ratio slave's window. Its SP is ratio x wild flow, so a moving SP is not an
 * operator change (SP checks off); it is judged on how well it follows plus the ratio error, and never on the ratio while
 * the wild flow is very low (the actual ratio is then noise over a near-zero denominator).
 *
 * <ul>
 *   <li>wild flow: the WILD_FLOW member loop's PV (fanned out to this loop), else the member signal {@code wild_flow};</li>
 *   <li>ratio setting: the member signal {@code ratio_sp}, else the structure setting {@code ratio};</li>
 *   <li>"very low": the setting {@code ratioLowWildFlow}, else 5 % of the wild flow loop's span, else 5 % of the window's
 *       highest wild flow;</li>
 *   <li>judged samples: slave in CAS / RCAS (its normal mode), wild flow and ratio known, wild flow at or above the limit.</li>
 * </ul>
 */
public final class RatioRules {

    private RatioRules() {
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
            if (w != null) maxWild = Math.max(maxWild, w);
            Double rs = MemberSignals.value(s, MemberSignals.RATIO_SP);
            if (rs != null && rs > 0) ratioSignal = true;
            else rs = m.ratio;
            r[i] = rs;
        }
        a.wildFlowSource = fromPartner ? "PARTNER_LOOP" : fromSignal ? "SIGNAL" : "NONE";
        a.ratioSource = ratioSignal ? "SIGNAL" : m.ratio != null ? "SETTING" : "NONE";
        a.lowWildFlowLimit = lowLimit(m, maxWild);
        double span = m.slaveSpLow != null && m.slaveSpHigh != null ? m.slaveSpHigh - m.slaveSpLow : Double.NaN;

        int active = 0, low = 0, judged = 0, withSignals = 0, ratioOut = 0, linkOut = 0, followOut = 0, good = 0;
        List<Double> errors = new ArrayList<>();
        for (int i = 0; i < n; i++) {
            CplmNormalizedSample s = own.get(i);
            if (wf[i] != null && r[i] != null) withSignals++;
            if (!NormalMode.in("CAS", s.mode)) continue;
            active++;
            if (wf[i] == null || r[i] == null || !s.isGoodQuality()) continue;
            if (wf[i] < a.lowWildFlowLimit) { low++; continue; }
            judged++;
            double expected = r[i] * wf[i];
            double err = Math.abs(s.pv / wf[i] - r[i]) / r[i] * 100.0;
            errors.add(err);
            if (err > TypeDefaults.RATIO_ERROR_BAND_PCT) ratioOut++;
            double linkTol = (Double.isFinite(span) && span > 0 ? span : Math.max(Math.abs(expected), 1e-9))
                    * RoleDefaults.LINK_TOLERANCE_PCT_OF_SPAN / 100.0;
            if (Math.abs(s.sp - expected) > linkTol) linkOut++;
            double followTol = (Double.isFinite(span) && span > 0 ? span : Math.max(Math.abs(s.sp), 1e-9))
                    * RoleDefaults.FOLLOW_BAND_PCT_OF_SPAN / 100.0;
            if (Math.abs(s.sp - s.pv) > followTol) followOut++;
            if (Math.abs(s.sp - s.pv) <= goodErrorBand) good++;
        }
        a.signalShare = n == 0 ? 0.0 : (double) withSignals / n;
        a.signalState = TypeEvaluator.signalState(a.signalShare);
        a.activeShare = n == 0 ? 0.0 : (double) active / n;
        a.lowWildFlowShare = n == 0 ? 0.0 : (double) low / n;
        a.ownJudgedShare = 1.0;
        a.ownMaskedSamples = judged;
        if (judged > 0) a.ownMaskedGoodErrorPct = (double) good / judged;
        boolean enough = judged >= RoleDefaults.MIN_PAIR_SAMPLES;
        if (enough) {
            Collections.sort(errors);
            a.ratioErrorMedianPct = errors.get(errors.size() / 2);
            a.ratioErrorOutsideShare = (double) ratioOut / judged;
            a.ratioLinkMismatchShare = (double) linkOut / judged;
            a.followOutsideShare = (double) followOut / judged;
        }
        a.ratioErrorState = !enough ? "NOT_RESOLVABLE" : a.ratioErrorOutsideShare > TypeDefaults.RATIO_ERROR_MAX_SHARE ? "HIGH" : "OK";
        a.ratioLinkState = !enough ? "NOT_RESOLVABLE"
                : a.ratioLinkMismatchShare > RoleDefaults.LINK_MISMATCH_MAX_SHARE ? "CHECK_RATIO_LINK" : "OK";
        a.followState = !enough ? "NOT_RESOLVABLE"
                : a.followOutsideShare > RoleDefaults.FOLLOW_OUTSIDE_MAX_SHARE ? "NOT_FOLLOWING" : "FOLLOWS";
        a.spQuietShare = TypeEvaluator.quietShare(own, s -> s.sp, Double.isFinite(span) && span > 0 ? span : Double.NaN,
                RoleDefaults.SP_QUIET_BAND_PCT_OF_SPAN, RoleDefaults.SP_QUIET_HOLD_S);
        if ("HIGH".equals(a.ratioErrorState)) a.flag("RATIO_ERROR_HIGH");
        if ("CHECK_RATIO_LINK".equals(a.ratioLinkState)) a.flag("RATIO_CHECK_LINK");
        if (a.lowWildFlowShare >= 1.0 - RoleDefaults.ROLE_JUDGED_MIN_SHARE) a.flag("RATIO_LOW_WILD_FLOW");
        if ("NONE".equals(a.wildFlowSource) || "NONE".equals(a.ratioSource)) a.reason = "WILD_FLOW_OR_RATIO_MISSING";
        return a;
    }

    /** The "very low wild flow" limit in the wild flow's engineering unit. */
    static double lowLimit(CplmLoopStructure.Membership m, double maxWild) {
        if (m.ratioLowWildFlow != null) return m.ratioLowWildFlow;
        if (m.wildFlowLow != null && m.wildFlowHigh != null && m.wildFlowHigh > m.wildFlowLow) {
            return m.wildFlowLow + (m.wildFlowHigh - m.wildFlowLow) * TypeDefaults.RATIO_LOW_WILD_FLOW_PCT_OF_SPAN / 100.0;
        }
        return maxWild * TypeDefaults.RATIO_LOW_WILD_FLOW_SHARE_OF_MAX;
    }
}
