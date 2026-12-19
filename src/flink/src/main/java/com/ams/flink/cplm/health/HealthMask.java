package com.ams.flink.cplm.health;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ArrayNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * CHG-410 / CHG-414 (R02 12.2, 12.3, 12.4; H4, H10): the parts of a time span in which ONE signal's device made its
 * measurement unusable, as intervals - so a dependent calculation removes exactly that time instead of judging the whole
 * window by a share (the former 50 % / 10 % window rule). Two conditions mask:
 * <ul>
 *   <li>{@link #INVALID}: NE107 F or a BAD / invalid measurement on a diagnostic that reaches the signal. The source's
 *       own diagnostic (code, category, text) is kept on the span; it is never re-labelled as a physically failed
 *       transmitter.</li>
 *   <li>{@link #FUNCTION_CHECK}: NE107 C (function check: simulation, calibration) on a diagnostic that reaches the
 *       signal. The value may look perfect (E13: a simulated PV equal to SP), so the time earns no performance credit and
 *       teaches no model.</li>
 * </ul>
 * A diagnostic on an unrelated function (another output of the device) does not mask (T27). M alone is advisory and
 * never masks; it never cancels an F on another diagnostic (T26). Time with no linked device, or a linked device that
 * never reported, is {@link #unknownMs} - not verified healthy, never masked.
 *
 * <p>Simulation coverage: only the transmitter's own C (PRM) is seen. The DCS block's simulation status is not supplied
 * yet (D11), so {@link #SIMULATION_COVERAGE} reads NOT_VERIFIED - never "no simulation".
 */
public final class HealthMask implements Serializable {
    private static final long serialVersionUID = 1L;
    public static final String INVALID = "INVALID";
    public static final String FUNCTION_CHECK = "FUNCTION_CHECK";
    /** D11 pending: the DCS simulation / substitution status of the used PV is not available to CPA. */
    public static final String SIMULATION_COVERAGE = "NOT_VERIFIED";

    /** One masked interval [fromMs, toMs) and why. */
    public static final class Span implements Serializable {
        private static final long serialVersionUID = 1L;
        public final long fromMs;
        public final long toMs;
        /** {@link #INVALID} or {@link #FUNCTION_CHECK}. */
        public final String condition;
        /** The policy's worst reason (F_AFFECTS_SIGNAL, MEASUREMENT_INVALID, C_TEST_ACTIVE). */
        public final String reason;
        public final String deviceId;
        /** Every condition active on the signal then (none erases another). */
        public final List<String> conditions;
        /** The source's diagnostics, as written ("code (category): text"). */
        public final List<String> diagnostics;

        Span(long fromMs, long toMs, String condition, String reason, String deviceId, List<String> conditions, List<String> diagnostics) {
            this.fromMs = fromMs;
            this.toMs = toMs;
            this.condition = condition;
            this.reason = reason == null ? "" : reason;
            this.deviceId = deviceId == null ? "" : deviceId;
            this.conditions = new ArrayList<>(conditions == null ? Collections.emptyList() : conditions);
            this.diagnostics = new ArrayList<>(diagnostics == null ? Collections.emptyList() : diagnostics);
        }

        public long lengthMs() {
            return toMs - fromMs;
        }

        boolean continues(Span o) {
            return o.fromMs == toMs && condition.equals(o.condition) && reason.equals(o.reason) && deviceId.equals(o.deviceId)
                    && conditions.equals(o.conditions) && diagnostics.equals(o.diagnostics);
        }

        Span extendTo(long to) {
            return new Span(fromMs, to, condition, reason, deviceId, conditions, diagnostics);
        }
    }

    public final String lane;
    public final long startMs;
    public final long endMs;
    /** False when no health is known for the span at all (no lane): callers must not read it as healthy. */
    public final boolean known;
    public final List<Span> excluded;
    /** Time inside the span with no device state (unlinked, never reported). */
    public final long unknownMs;

    HealthMask(String lane, long startMs, long endMs, boolean known, List<Span> excluded, long unknownMs) {
        this.lane = lane == null ? "" : lane;
        this.startMs = startMs;
        this.endMs = endMs;
        this.known = known;
        this.excluded = new ArrayList<>(excluded);
        this.unknownMs = unknownMs;
    }

    /** Nothing known (no lane, or no health at all). */
    public static HealthMask unknown(String lane, long startMs, long endMs) {
        return new HealthMask(lane, startMs, endMs, false, Collections.emptyList(), Math.max(0, endMs - startMs));
    }

    /** Adds one swept segment; adjacent identical spans are merged. */
    static void add(List<Span> out, Span s) {
        if (s.lengthMs() <= 0) return;
        if (!out.isEmpty() && out.get(out.size() - 1).continues(s)) {
            out.set(out.size() - 1, out.get(out.size() - 1).extendTo(s.toMs));
        } else {
            out.add(s);
        }
    }

    public boolean any() {
        return !excluded.isEmpty();
    }

    public boolean any(String condition) {
        for (Span s : excluded) if (s.condition.equals(condition)) return true;
        return false;
    }

    public long excludedMs() {
        return covered(null);
    }

    public long excludedMs(String condition) {
        return covered(condition);
    }

    /** The masked time, overlaps counted once (a union of several lanes may overlap). */
    private long covered(String condition) {
        List<Span> sorted = new ArrayList<>();
        for (Span s : excluded) if (condition == null || s.condition.equals(condition)) sorted.add(s);
        sorted.sort((a, b) -> Long.compare(a.fromMs, b.fromMs));
        long ms = 0, reach = Long.MIN_VALUE;
        for (Span s : sorted) {
            long from = Math.max(s.fromMs, reach);
            if (s.toMs > from) ms += s.toMs - from;
            reach = Math.max(reach, s.toMs);
        }
        return ms;
    }

    /** The span's usable time: its length minus the masked intervals (unknown time is not masked, see {@link #unknownMs}). */
    public long eligibleMs() {
        return Math.max(0, endMs - startMs - excludedMs());
    }

    /** Whether a sample at {@code tMs} may be used (false inside a masked interval). */
    public boolean usableAt(long tMs) {
        for (Span s : excluded) if (tMs >= s.fromMs && tMs < s.toMs) return false;
        return true;
    }

    /** The first span of {@code condition} (null when none). */
    public Span first(String condition) {
        for (Span s : excluded) if (s.condition.equals(condition)) return s;
        return null;
    }

    /** The union of several masks over the same span (e.g. a loop's positioners). */
    public static HealthMask union(String lane, long startMs, long endMs, List<HealthMask> masks) {
        List<Span> all = new ArrayList<>();
        boolean known = false;
        long unknown = Math.max(0, endMs - startMs);
        for (HealthMask m : masks) {
            if (m == null || !m.known) continue;
            known = true;
            all.addAll(m.excluded);
            unknown = Math.min(unknown, m.unknownMs);
        }
        all.sort((a, b) -> Long.compare(a.fromMs, b.fromMs));
        return known ? new HealthMask(lane, startMs, endMs, true, all, unknown) : unknown(lane, startMs, endMs);
    }

    public ObjectNode toJson(ObjectNode n) {
        n.put("lane", lane);
        n.put("start_ms", startMs);
        n.put("end_ms", endMs);
        n.put("known", known);
        n.put("eligible_ms", eligibleMs());
        n.put("excluded_ms", excludedMs());
        n.put("unknown_ms", unknownMs);
        ArrayNode a = n.putArray("excluded");
        for (Span s : excluded) {
            ObjectNode o = a.addObject();
            o.put("from_ms", s.fromMs);
            o.put("to_ms", s.toMs);
            o.put("condition", s.condition);
            o.put("reason", s.reason);
            o.put("device_id", s.deviceId);
            ArrayNode c = o.putArray("conditions");
            for (String x : s.conditions) c.add(x);
            ArrayNode d = o.putArray("diagnostics");
            for (String x : s.diagnostics) d.add(x);
        }
        return n;
    }
}
