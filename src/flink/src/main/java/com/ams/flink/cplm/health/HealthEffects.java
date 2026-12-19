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
 * serves, read across the window (CHG-302). A table, never arithmetic on flags. The R02 review (CHG-410..414) replaced
 * the window-share rule for the signal a calculation USES by interval masking ({@link HealthMask}):
 *
 * <pre>
 *                         PV transmitter (used PV)     valve positioner (VP/OP)   redundant / compensation /   partner (cascade)
 *                                                                                 dependency
 * F / invalid, any time   that time is not usable:     valve checks off (G7-G9,  limited                      PV: pair cause INSTRUMENT
 *                         the window's figures hold    G14), PV figures stay                                  (rule 1); this loop limited
 *                         it, so no verdict (exact
 *                         diagnostic named, never
 *                         "transmitter failed")
 * C function check /      the same: no performance     limited                   limited                      limited by partner
 *   simulation, any time  credit, no model learning
 * S out of specification  limited                      limited                   limited                      limited by partner
 * M maintenance           note only (never cancels an independent F / BAD)
 * stale/unknown/offline   limited                      limited                   limited                      limited by partner
 * linked, never reported  not checked (never healthy, a caveat; never excludes)
 * code 30 "No comm"       the last real state's effect + a note (never F)
 * no device linked        not configured (as before H2)
 * </pre>
 *
 * The used-PV rows (F and C) apply in watch-only too ({@code HealthFusion}): R02 12.3 - watching validates NEW policy,
 * it never suspends the exclusion of unusable or simulated data. The long-window features are computed from all samples
 * (the Long job has no health stream), so the window is the unit the masked time is removed from: every window that
 * holds masked PV time is excluded, every window outside it keeps its result, and the verdict carries the exact masked
 * intervals ({@code pv_mask}) for the KPI reads. {@link #BLOCK_SHARE} stays only for the cascade pair's whole-span
 * validity ({@link PairHealthInput}); {@link #MATERIAL_SHARE} for the limited / partner caveats.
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

    /** The loop's own PV transmitter lane (the measurement its calculations use), or null. */
    public static LaneShare pvLane(HealthLanes h) {
        LaneShare pv = h == null ? null : h.share("PV");
        return pv != null && pv.transmitter() ? pv : null;
    }

    /**
     * CHG-410 / CHG-414 (H4, H10): the used PV was invalid (F / BAD) or in a function check (C, simulation) for some time
     * of the window - that time is not usable, and the window's figures include it, so the window gives no verdict.
     */
    public static boolean pvExcluded(HealthLanes h) {
        LaneShare pv = pvLane(h);
        return pv != null && (pv.fail > 0 || pv.functionCheck > 0);
    }

    /**
     * The exclusion's reason: the exact condition and the source's own diagnostic. Never "transmitter failed": F / BAD
     * says the measurement is not valid, not that the instrument is physically broken (R02 12, 12.3).
     */
    public static String pvReason(HealthLanes h) {
        LaneShare pv = pvLane(h);
        if (pv == null) return "";
        List<String> what = new ArrayList<>();
        if (pv.fail > 0) what.add("measurement not valid (NE107 F / bad)");
        if (pv.functionCheck > 0) what.add("function check or simulation (NE107 C)");
        StringBuilder b = new StringBuilder("PV of ").append(pv.deviceId).append(" not usable for ")
                .append(pct(pv.fail + pv.functionCheck)).append(" of the window: ").append(String.join(", ", what));
        if (!pv.diagnostics.isEmpty()) b.append("; diagnostic ").append(String.join("; ", pv.diagnostics));
        else if (!pv.worstReason.isEmpty()) b.append(" (").append(pv.worstReason).append(")");
        return b.toString();
    }

    /**
     * A valve positioner of this loop reported F / invalid for some time of the window: no valve finding, PV figures stay
     * (R02 12.3: the positioner's own issue is kept; only the valve methods that read its position are invalid).
     */
    public static boolean positionerFails(HealthLanes h) {
        for (LaneShare s : lanes(h)) if (!s.partner() && s.positioner() && s.fail > 0) return true;
        return false;
    }

    /** One of this loop's own lanes limits a claim for a material part of the window. */
    public static boolean ownLimited(HealthLanes h) {
        if (h != null && h.mandatory) return false;                             // watch-only: only the used-PV exclusion applies
        for (LaneShare s : lanes(h)) if (!s.partner() && s.bad() >= MATERIAL_SHARE) return true;
        return false;
    }

    /** The effects in a fixed order (they ride the verdict's health_lanes and the HEALTH_EFFECT record). */
    public static List<String> effects(HealthLanes h) {
        List<String> out = new ArrayList<>();
        if (h == null || !h.windowed) return out;
        LaneShare pv = pvLane(h);
        boolean partnerBad = false, notChecked = false, functionCheck = false, note = false, noComm = false, shortFault = false;
        for (LaneShare s : lanes(h)) {
            boolean masked = s == pv || (!s.partner() && s.positioner());   // CHG-414: these mask any fault, never "short"
            if (s.partner() && s.bad() >= MATERIAL_SHARE) partnerBad = true;
            if (s.notChecked >= MATERIAL_SHARE) notChecked = true;
            if (s == pv && s.functionCheck > 0) functionCheck = true;
            if (s.note > 0) note = true;
            if (s.noComm > 0) noComm = true;
            if (!masked && s.fail > 0 && s.fail < MATERIAL_SHARE) shortFault = true;
        }
        if (pvExcluded(h)) out.add(WINDOW_EXCLUDED);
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
        if (h != null && h.mandatory) {
            // watch-only: the used-PV exclusion is applied (R02 12.3); its function-check flag says why, nothing else
            if (effects(h).contains(FUNCTION_CHECK)) out.add("HEALTH_" + FUNCTION_CHECK);
            return out;
        }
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
     * CHG-414 (R02 12.4): the span asked for is honoured (a segment of the window reads that segment), and the masks give
     * the exact unusable intervals of each signal, so a slave's local tracking stays measurable while its master's PV is
     * invalid.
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
            return validity(share(key(loopId, "PV"), start, end));
        }

        @Override
        public Validity positioner(String loopId, long start, long end) {
            LaneShare worst = null;
            for (String k : positionerKeys(loopId)) {
                LaneShare s = share(k, start, end);
                if (s != null && (worst == null || s.fail > worst.fail)) worst = s;   // the worst valve counts
            }
            return validity(worst);
        }

        @Override
        public HealthMask measurementMask(String loopId, long start, long end) {
            String k = key(loopId, "PV");
            return k == null ? HealthMask.unknown("PV", start, end) : h.mask(k, start, end);
        }

        @Override
        public HealthMask positionerMask(String loopId, long start, long end) {
            List<HealthMask> masks = new ArrayList<>();
            for (String k : positionerKeys(loopId)) masks.add(h.mask(k, start, end));
            return HealthMask.union("VP", start, end, masks);
        }

        /** The lane key holding {@code role} of {@code loopId}: own lane, or the partner lane for that partner; else null. */
        private String key(String loopId, String role) {
            if (h == null || loopId == null) return null;
            if (loopId.equalsIgnoreCase(own)) return h.share(role) == null ? null : role;
            LaneShare p = h.share("PARTNER_" + role);
            return p != null && loopId.equalsIgnoreCase(p.partnerLoopId) ? "PARTNER_" + role : null;
        }

        /** The loop's positioner lanes: VP, and for the own loop without a VP lane its positioners on OP (one per valve). */
        private List<String> positionerKeys(String loopId) {
            List<String> keys = new ArrayList<>();
            String vp = key(loopId, "VP");
            if (vp != null) keys.add(vp);
            if (h != null && vp == null && loopId != null && loopId.equalsIgnoreCase(own)) {
                for (Map.Entry<String, LaneShare> e : h.laneShares().entrySet()) {
                    LaneShare x = e.getValue();
                    if (!x.partner() && "OP".equals(x.signalRole) && x.positioner()) keys.add(e.getKey());
                }
            }
            return keys;
        }

        /** The lane over the span asked for (the window reading when no timeline is held). */
        private LaneShare share(String key, long start, long end) {
            return key == null ? null : h.shareOver(key, start, end);
        }

        private static Validity validity(LaneShare s) {
            if (s == null) return Validity.UNKNOWN;
            if (s.fail >= BLOCK_SHARE) return Validity.INVALID;
            // CHG-414: VALID only with no unusable time in the span - a partly invalid span is not valid (read the mask)
            if (s.fail <= 0 && s.functionCheck <= 0 && s.healthy + s.note >= 1.0 - BLOCK_SHARE) return Validity.VALID;
            return Validity.UNKNOWN;
        }
    }

    static String pct(double share) {
        long p = Math.round(share * 100);
        if (p == 0 && share > 0) return "under 1 %";
        return String.format(Locale.ROOT, "%d %%", p);
    }

    /** For tests and the effect record: lane -> share JSON already in {@link HealthLanes#toJson}. */
    public static Map<String, LaneShare> sharesOf(HealthLanes h) {
        return h == null ? new java.util.TreeMap<>() : h.laneShares();
    }
}
