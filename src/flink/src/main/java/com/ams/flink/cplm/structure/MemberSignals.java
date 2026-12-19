package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.contract.RoleObservation;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * CHG-359 (loop types Phase 5, item 5.1): reading a member signal (wild_flow, ratio_sp, vp_b, sel, ff, ff_on - parsed into
 * the sample's role map by TupleCodec) and a partner loop's aligned sample. A value counts only when it is GOOD and not
 * older than {@link TypeDefaults#MEMBER_SIGNAL_MAX_AGE_S}; anything else is "no value", never a guess.
 */
public final class MemberSignals {

    public static final String WILD_FLOW = "wild_flow", RATIO_SP = "ratio_sp", VP_B = "vp_b", SEL = "sel", FF = "ff", FF_ON = "ff_on";

    private static final long MAX_AGE_MS = (long) (TypeDefaults.MEMBER_SIGNAL_MAX_AGE_S * 1000);

    private MemberSignals() {
    }

    /** The signal's value on this sample, or null (absent, not GOOD, not finite or too old). */
    public static Double value(CplmNormalizedSample s, String role) {
        RoleObservation o = s == null ? null : s.role(role);
        if (o == null || o.value == null || !Double.isFinite(o.value) || !o.isGood()) return null;
        if (o.ageMs > MAX_AGE_MS) return null;
        return o.value;
    }

    /**
     * R02 12.1 (CHG-400, item H2): the loop's own VP only when it is usable evidence - the same rule as everywhere else
     * ({@link CplmNormalizedSample#vpEligible}: GOOD and not held longer than {@code maxAgeS}); null otherwise.
     */
    public static Double vp(CplmNormalizedSample s, double maxAgeS) {
        if (s == null || s.vp == null || !Double.isFinite(s.vp) || !s.vpEligible(maxAgeS)) return null;
        return s.vp;
    }

    /** True when the sample carries a VP value at all (usable or not): a present but unusable VP is a feedback fault. */
    public static boolean vpPresent(CplmNormalizedSample s) {
        return s != null && s.vp != null;
    }

    /** True when the sample carries the member signal (whatever its quality or age). */
    public static boolean present(CplmNormalizedSample s, String role) {
        RoleObservation o = s == null ? null : s.role(role);
        return o != null && o.value != null;
    }

    /** True when any sample carries the signal (present, whatever its quality). */
    public static boolean anyPresent(List<CplmNormalizedSample> samples, String role) {
        for (CplmNormalizedSample s : samples) if (s.role(role) != null) return true;
        return false;
    }

    /** The samples sorted by time (a copy). */
    public static List<CplmNormalizedSample> sorted(List<CplmNormalizedSample> in) {
        if (in == null || in.isEmpty()) return Collections.emptyList();
        List<CplmNormalizedSample> out = new ArrayList<>(in);
        out.sort((a, b) -> Long.compare(a.eventTsMs, b.eventTsMs));
        return out;
    }

    /** The partner's newest sample at or before {@code ts}, at most the member-signal age old; null otherwise. */
    public static CplmNormalizedSample at(List<CplmNormalizedSample> sortedPartner, long ts) {
        if (sortedPartner == null || sortedPartner.isEmpty()) return null;
        int lo = 0, hi = sortedPartner.size() - 1, found = -1;
        while (lo <= hi) {
            int mid = (lo + hi) >>> 1;
            if (sortedPartner.get(mid).eventTsMs <= ts) { found = mid; lo = mid + 1; } else hi = mid - 1;
        }
        if (found < 0) return null;
        CplmNormalizedSample p = sortedPartner.get(found);
        return ts - p.eventTsMs <= MAX_AGE_MS ? p : null;
    }

    /** A partner's PV at {@code ts} when that sample is GOOD; null otherwise. */
    public static Double partnerPv(List<CplmNormalizedSample> sortedPartner, long ts) {
        CplmNormalizedSample p = at(sortedPartner, ts);
        return p == null || !p.isGoodQuality() || !Double.isFinite(p.pv) ? null : p.pv;
    }
}
