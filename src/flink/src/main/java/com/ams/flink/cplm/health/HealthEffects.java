package com.ams.flink.cplm.health;

import com.ams.flink.cplm.fusion.HealthLanes;
import com.ams.flink.cplm.structure.PairHealthInput;
import com.ams.flink.cplm.structure.RoleDefaults;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Map;

/**
 * CHG-303 (H2.2, SME note 4.2-4.3): what a device state does to a loop's result, by NE107 state x the signal the device
 * serves, read across the window (CHG-302). A table, never arithmetic on flags:
 *
 * <pre>
 *                         PV transmitter        valve positioner (VP/OP)   redundant / compensation /   partner (cascade)
 *                                                                          dependency
 * F, >= 50 % of window    window excluded,      valve checks off (G7-G9,  limited                      PV: pair cause INSTRUMENT
 *                         cause instrument      G14), PV figures stay                                  (rule 1); this loop limited
 * F, 10-50 %              limited               limited                   limited                      limited by partner
 * F, under 10 %           note (short fault)    note                      note                         note
 * C function check        limited; no models    limited                   limited                      limited by partner
 * S out of specification  limited               limited                   limited                      limited by partner
 * M maintenance           note only             note only                 note only                    note only
 * stale/unknown/offline   limited               limited                   limited                      limited by partner
 * linked, never reported  not checked (never healthy, a caveat; never excludes)
 * code 30 "No comm"       the last real state's effect + a note (never F)
 * no device linked        not configured (as before H2)
 * </pre>
 *
 * The shares come from {@link LaneShare}; {@link #BLOCK_SHARE} is the cascade rule-1 share ({@link RoleDefaults#INSTRUMENT_BAD_SHARE}),
 * {@link #MATERIAL_SHARE} the freeze rule's "material" share (P1-1).
 */
public final class HealthEffects {
    public static final double BLOCK_SHARE = RoleDefaults.INSTRUMENT_BAD_SHARE;
    public static final double MATERIAL_SHARE = 0.10;

    public static final String WINDOW_EXCLUDED = "WINDOW_EXCLUDED";
    public static final String POSITIONER_FAILED = "POSITIONER_FAILED";
    public static final String LIMITED = "LIMITED";
    public static final String LIMITED_BY_PARTNER = "LIMITED_BY_PARTNER";
    public static final String NOT_CHECKED = "NOT_CHECKED";
    public static final String FUNCTION_CHECK = "FUNCTION_CHECK";
    public static final String MAINTENANCE = "MAINTENANCE";
    public static final String NO_COMM = "NO_COMM";
    public static final String SHORT_FAULT = "SHORT_FAULT";

    private HealthEffects() {
    }

    private static Iterable<LaneShare> lanes(HealthLanes h) {
        return h == null ? new ArrayList<>() : h.laneShares().values();
    }

    /** The PV transmitter failed for at least half of the window: no verdict, cause instrument. */
    public static boolean pvFails(HealthLanes h) {
        LaneShare pv = h == null ? null : h.share("PV");
        return pv != null && pv.transmitter() && pv.fail >= BLOCK_SHARE;
    }

    public static String pvReason(HealthLanes h) {
        LaneShare pv = h == null ? null : h.share("PV");
        if (pv == null) return "";
        return "PV transmitter " + pv.deviceId + " failed for " + pct(pv.fail) + " of the window (" + pv.worstReason + ")";
    }

    /** A valve positioner of this loop failed for at least half of the window: no valve finding, PV figures stay. */
    public static boolean positionerFails(HealthLanes h) {
        for (LaneShare s : lanes(h)) if (s.positioner() && s.fail >= BLOCK_SHARE) return true;
        return false;
    }

    /** One of this loop's own lanes limits a claim for a material part of the window. */
    public static boolean ownLimited(HealthLanes h) {
        for (LaneShare s : lanes(h)) if (!s.partner() && s.bad() >= MATERIAL_SHARE) return true;
        return false;
    }

    /** The effects in a fixed order (they ride the verdict's health_lanes and the HEALTH_EFFECT record). */
    public static List<String> effects(HealthLanes h) {
        List<String> out = new ArrayList<>();
        if (h == null || !h.windowed) return out;
        boolean partnerBad = false, notChecked = false, functionCheck = false, note = false, noComm = false, shortFault = false;
        for (LaneShare s : lanes(h)) {
            if (s.partner() && s.bad() >= MATERIAL_SHARE) partnerBad = true;
            if (s.notChecked >= MATERIAL_SHARE) notChecked = true;
            if ("PV".equals(s.signalRole) && !s.partner() && s.functionCheck >= MATERIAL_SHARE) functionCheck = true;
            if (s.note > 0) note = true;
            if (s.noComm > 0) noComm = true;
            if (s.fail > 0 && s.fail < MATERIAL_SHARE) shortFault = true;
        }
        if (pvFails(h)) out.add(WINDOW_EXCLUDED);
        if (positionerFails(h)) out.add(POSITIONER_FAILED);
        if (ownLimited(h)) out.add(LIMITED);
        if (partnerBad) out.add(LIMITED_BY_PARTNER);
        if (notChecked) out.add(NOT_CHECKED);
        if (functionCheck) out.add(FUNCTION_CHECK);
        if (note) out.add(MAINTENANCE);
        if (noComm) out.add(NO_COMM);
        if (shortFault) out.add(SHORT_FAULT);
        return out;
    }

    /**
     * The observability flags an effect adds to the verdict (HEALTH_LIMITED and HEALTH_NOT_CONFIGURED come from the
     * engine's existing two lines, through {@link HealthLanes#anyLimited} / {@link HealthLanes#configured}).
     */
    public static List<String> flags(HealthLanes h) {
        List<String> out = new ArrayList<>();
        for (String e : effects(h)) {
            if (WINDOW_EXCLUDED.equals(e) || LIMITED.equals(e)) continue;
            out.add("HEALTH_" + e);
        }
        return out;
    }

    public static void writeEffects(ObjectNode n, HealthLanes h) {
        ArrayNode a = n.putArray("effects");
        for (String e : effects(h)) a.add(e);
    }

    /**
     * CHG-303: the instrument hook of cascade cause rule 1 (Phase 2's {@link PairHealthInput}), from the lanes: this
     * loop's PV transmitter and positioner, and the partner's ({@code PARTNER_PV} / {@code PARTNER_VP}). Both loops of a
     * pair hold both devices, so both decide the same cause. UNKNOWN when nothing is known; never a fault by itself.
     */
    public static PairHealthInput pairInput(HealthLanes h, String ownLoopId) {
        return new LanesInput(h, ownLoopId);
    }

    static final class LanesInput implements PairHealthInput {
        private static final long serialVersionUID = 1L;
        private final HealthLanes h;
        private final String own;

        LanesInput(HealthLanes h, String own) {
            this.h = h;
            this.own = own;
        }

        @Override
        public Validity measurement(String loopId, long start, long end) {
            return validity(lane(loopId, "PV"));
        }

        @Override
        public Validity positioner(String loopId, long start, long end) {
            LaneShare s = lane(loopId, "VP");
            if (s == null && loopId != null && loopId.equalsIgnoreCase(own)) {
                // the loop's own positioners on OP (one lane per valve): the worst counts
                for (LaneShare x : lanes(h)) {
                    if (!x.partner() && "OP".equals(x.signalRole) && x.positioner() && (s == null || x.fail > s.fail)) s = x;
                }
            }
            return validity(s);
        }

        private LaneShare lane(String loopId, String role) {
            if (h == null || loopId == null) return null;
            if (loopId.equalsIgnoreCase(own)) return h.share(role);
            LaneShare p = h.share("PARTNER_" + role);
            return p != null && loopId.equalsIgnoreCase(p.partnerLoopId) ? p : null;
        }

        private static Validity validity(LaneShare s) {
            if (s == null) return Validity.UNKNOWN;
            if (s.fail >= BLOCK_SHARE) return Validity.INVALID;
            if (s.healthy + s.note >= 1.0 - BLOCK_SHARE) return Validity.VALID;
            return Validity.UNKNOWN;
        }
    }

    static String pct(double share) {
        return String.format(Locale.ROOT, "%d %%", Math.round(share * 100));
    }

    /** For tests and the effect record: lane -> share JSON already in {@link HealthLanes#toJson}. */
    public static Map<String, LaneShare> sharesOf(HealthLanes h) {
        return h == null ? new java.util.TreeMap<>() : h.laneShares();
    }
}
