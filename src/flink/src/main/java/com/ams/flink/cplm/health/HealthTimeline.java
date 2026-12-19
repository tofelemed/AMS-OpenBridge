package com.ams.flink.cplm.health;

import java.util.ArrayList;
import java.util.Collection;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;
import java.util.TreeSet;

/**
 * CHG-302 (H2.3, fault 5): a loop's health over time, from the LOOP_CONTEXT records the fusion job keeps (or the
 * recalculation rebuilds). Each H2 record is one lane interval [from, to) with a revision; a window reads every lane
 * across its whole length:
 * <ul>
 *   <li>at each instant the record with the highest revision wins (a late correction rewrites only the past it covers),
 *       then the latest start (a newer state, a replaced device, a device that reported after its NOT_CHECKED start)</li>
 *   <li>a revision never ends the live state: it is a separate record, so the open interval stays open (fault 5)</li>
 * </ul>
 * Records written before H2 (no switch on them) are kept apart and read exactly as before: the newest per role.
 */
public final class HealthTimeline {
    /** Fusion keeps lane intervals that end within this horizon before the newest window end (24 h windows + margin). */
    public static final long HORIZON_MS = 26L * 3_600_000L;

    private final List<LoopHealthContextRecord> h2 = new ArrayList<>();
    private final Map<String, LoopHealthContextRecord> legacy = new TreeMap<>();

    public static HealthTimeline of(Collection<LoopHealthContextRecord> records) {
        HealthTimeline t = new HealthTimeline();
        if (records == null) return t;
        for (LoopHealthContextRecord r : records) {
            if (r == null) continue;
            if (r.isH2()) {
                t.h2.add(r);
            } else if (r.role != null && !r.role.isEmpty()) {
                LoopHealthContextRecord prev = t.legacy.get(r.role);
                if (prev == null || r.emittedAtMs >= prev.emittedAtMs) t.legacy.put(r.role, r);
            }
        }
        return t;
    }

    /** The state key a record is kept under in the fusion job: one entry per lane interval (H2), per role (before H2). */
    public static String stateKey(LoopHealthContextRecord r) {
        if (!r.isH2()) return r.role;
        return r.role + "|" + (r.hasInterval ? r.fromMs : -1L) + "|" + r.revision;
    }

    /** Whether a kept record can no longer touch a window ending after {@code newestWindowEndMs}. */
    public static boolean expired(LoopHealthContextRecord r, long newestWindowEndMs) {
        return r.isH2() && r.hasInterval && r.toMs != null && r.toMs < newestWindowEndMs - HORIZON_MS;
    }

    /** True when the loop has records from the H2 context job; its older pre-H2 records are then ignored. */
    public boolean isH2() {
        return !h2.isEmpty();
    }

    /** The newest per role of the pre-H2 records (the old reading, unchanged). */
    public Map<String, LoopHealthContextRecord> legacy() {
        return new HashMap<>(legacy);
    }

    /** The loop's watch-only timeline, from its newest H2 record. */
    public List<HealthModes.Step> modes() {
        LoopHealthContextRecord newest = null;
        for (LoopHealthContextRecord r : h2) if (newest == null || r.emittedAtMs >= newest.emittedAtMs) newest = r;
        return newest == null ? new ArrayList<>() : HealthModes.parse(newest.modeHistoryJson);
    }

    public boolean enforcedAt(long atMs) {
        return HealthModes.enforced(modes(), atMs);
    }

    /** Every lane's share over [start, end), keyed by lane. */
    public Map<String, LaneShare> shares(long start, long end) {
        Map<String, List<LoopHealthContextRecord>> byLane = new TreeMap<>();
        for (LoopHealthContextRecord r : h2) {
            if (!r.hasInterval || r.isNotConfigured()) continue;
            byLane.computeIfAbsent(r.role, k -> new ArrayList<>()).add(r);
        }
        Map<String, LaneShare> out = new TreeMap<>();
        for (Map.Entry<String, List<LoopHealthContextRecord>> e : byLane.entrySet()) {
            LaneShare s = share(e.getKey(), e.getValue(), start, end);
            if (s.linked()) out.put(e.getKey(), s);
        }
        return out;
    }

    /**
     * CHG-410 / CHG-414 (R02 12.3, H4, H10): the intervals of {@code [start, end)} in which the lane's device made the
     * signal unusable (F / invalid, or C function check), swept exactly as {@link #share} sweeps - the record in force at
     * each instant decides. {@link HealthMask#unknown} when the loop has no such lane.
     */
    public HealthMask mask(String lane, long start, long end) {
        List<LoopHealthContextRecord> records = new ArrayList<>();
        for (LoopHealthContextRecord r : h2) {
            if (r.hasInterval && !r.isNotConfigured() && lane.equals(r.role)) records.add(r);
        }
        if (records.isEmpty() || end <= start) return HealthMask.unknown(lane, start, end);
        TreeSet<Long> cuts = cuts(records, start, end);
        List<HealthMask.Span> spans = new ArrayList<>();
        long unknown = 0;
        Long prev = null;
        for (Long cut : cuts) {
            if (prev != null) {
                LoopHealthContextRecord r = at(records, prev);
                String condition = r == null ? null : maskCondition(r);
                if (r == null || "UNKNOWN".equals(r.eligibility)) unknown += cut - prev;
                if (condition != null) {
                    List<String> conditions = r.conditions.isEmpty() ? java.util.Collections.singletonList(r.reason) : r.conditions;
                    HealthMask.add(spans, new HealthMask.Span(prev, cut, condition, r.reason, r.deviceId, conditions, r.diagnostics));
                }
            }
            prev = cut;
        }
        return new HealthMask(lane, start, end, true, spans, unknown);
    }

    /** INVALID for F / an invalid measurement, FUNCTION_CHECK for C; null for any usable state. */
    static String maskCondition(LoopHealthContextRecord r) {
        if (!"INELIGIBLE".equals(r.eligibility)) return null;
        return "LIMITED".equals(r.descriptiveEligibility) ? HealthMask.FUNCTION_CHECK : HealthMask.INVALID;
    }

    private static TreeSet<Long> cuts(List<LoopHealthContextRecord> records, long start, long end) {
        TreeSet<Long> cuts = new TreeSet<>();
        cuts.add(start);
        cuts.add(end);
        for (LoopHealthContextRecord r : records) {
            if (!overlaps(r, start, end)) continue;
            if (r.fromMs > start && r.fromMs < end) cuts.add(r.fromMs);
            if (r.toMs != null && r.toMs > start && r.toMs < end) cuts.add(r.toMs);
        }
        return cuts;
    }

    /**
     * Per lane, the record in force at the window's last instant (what the verdict's health_lanes shows); a lane that
     * ended inside the window shows its latest record. A revision of an earlier part of the window never displaces it.
     */
    public Map<String, LoopHealthContextRecord> newestPerLane(long start, long end) {
        Map<String, List<LoopHealthContextRecord>> byLane = new TreeMap<>();
        for (LoopHealthContextRecord r : h2) {
            if (!r.hasInterval || r.isNotConfigured() || !overlaps(r, start, end)) continue;
            byLane.computeIfAbsent(r.role, k -> new ArrayList<>()).add(r);
        }
        Map<String, LoopHealthContextRecord> out = new TreeMap<>();
        for (Map.Entry<String, List<LoopHealthContextRecord>> e : byLane.entrySet()) {
            LoopHealthContextRecord last = at(e.getValue(), end - 1);
            if (last == null) {
                for (LoopHealthContextRecord r : e.getValue()) {
                    if (last == null || endOf(r) > endOf(last) || (endOf(r) == endOf(last) && wins(r, last))) last = r;
                }
            }
            out.put(e.getKey(), last);
        }
        return out;
    }

    private static long endOf(LoopHealthContextRecord r) {
        return r.toMs == null ? Long.MAX_VALUE : r.toMs;
    }

    static LaneShare share(String lane, List<LoopHealthContextRecord> records, long start, long end) {
        LaneShare s = new LaneShare();
        s.laneKey = lane;
        double length = Math.max(1, end - start);
        TreeSet<Long> cuts = new TreeSet<>();
        cuts.add(start);
        cuts.add(end);
        LoopHealthContextRecord any = null;
        for (LoopHealthContextRecord r : records) {
            if (!overlaps(r, start, end)) continue;
            if (any == null || wins(r, any)) any = r;
            if (r.fromMs > start && r.fromMs < end) cuts.add(r.fromMs);
            if (r.toMs != null && r.toMs > start && r.toMs < end) cuts.add(r.toMs);
        }
        if (any != null) {
            s.signalRole = any.signalRole;
            s.linkKind = any.linkKind;
            s.partnerLoopId = any.partnerLoopId;
            s.deviceId = any.deviceId;
        }
        int worst = -1;
        Long prev = null;
        for (Long cut : cuts) {
            if (prev != null) {
                double w = (cut - prev) / length;
                LoopHealthContextRecord r = at(records, prev);
                int rank = classify(s, r, w);
                if (r != null && rank > worst) {
                    worst = rank;
                    s.worstReason = r.reason;
                }
                if (r != null && !r.isNotConfigured()) s.collect(r);              // CHG-412/413: conditions, freshness basis
            }
            prev = cut;
        }
        return s;
    }

    /** Adds {@code w} to the state the record says; returns a severity rank for the worst reason. */
    private static int classify(LaneShare s, LoopHealthContextRecord r, double w) {
        if (r == null || r.isNotConfigured()) { s.unlinked += w; return -1; }
        if (r.noComm) s.noComm += w;
        switch (r.eligibility) {
            case "INELIGIBLE":
                if ("LIMITED".equals(r.descriptiveEligibility)) { s.functionCheck += w; return 3; }
                s.fail += w;
                return 5;
            case "LIMITED": s.limited += w; return 2;
            case "UNKNOWN": s.notChecked += w; return 1;
            default:
                if ("M_CONTEXT_ONLY".equals(r.reason)) { s.note += w; return 0; }
                s.healthy += w;
                return -1;
        }
    }

    /** The record in force at {@code t}: highest revision, then latest start, then latest emission. */
    static LoopHealthContextRecord at(List<LoopHealthContextRecord> records, long t) {
        LoopHealthContextRecord best = null;
        for (LoopHealthContextRecord r : records) {
            if (r.fromMs > t || (r.toMs != null && r.toMs <= t)) continue;
            if (best == null || wins(r, best)) best = r;
        }
        return best;
    }

    private static boolean wins(LoopHealthContextRecord a, LoopHealthContextRecord b) {
        if (a.revision != b.revision) return a.revision > b.revision;
        if (a.fromMs != b.fromMs) return a.fromMs > b.fromMs;
        return a.emittedAtMs >= b.emittedAtMs;
    }

    private static boolean overlaps(LoopHealthContextRecord r, long start, long end) {
        return r.fromMs < end && (r.toMs == null || r.toMs > start);
    }
}
