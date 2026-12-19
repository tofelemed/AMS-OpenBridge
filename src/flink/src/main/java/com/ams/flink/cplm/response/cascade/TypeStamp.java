package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.structure.SplitRangeRules;
import com.ams.flink.cplm.structure.TypeDefaults;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

/**
 * CHG-365 (loop types Phase 5, item 5.6): the {@code structure} object on every System Response result of a ratio slave,
 * split-range controller, override candidate or feedforward controlled loop (written after {@code cascade}; a loop without
 * such a role has no such object). Common keys: method_id, structure_id, kind, role, input, own_mode_at_start / _at_end,
 * samples; per kind: ratio {@code model} INNER + {@code reference} REMOTE / LOCAL; split range {@code side},
 * {@code holdout_key}, {@code split_points}; override {@code selector}, {@code selected_share}; feedforward
 * {@code ff_moved}, {@code ff_range_pp}, {@code ff_band_pp}; {@code reason} when a signal or setting is missing.
 */
public final class TypeStamp {
    public static final String METHOD_ID = "structure-response/v1";
    private static final ObjectMapper M = new ObjectMapper();

    private TypeStamp() {
    }

    /** What the close decided for one event (side, feedforward range); built by {@link TypeResponseStep}. */
    static final class Facts {
        SplitRangeSides.Side side;
        String holdoutKey;
        int samples, selectedKnown, selectedSamples, ffValues;
        double ffLo = Double.NaN, ffHi = Double.NaN;
        String startMode;
    }

    /**
     * @param r      the role the event ran under; null when it closed because that role changed (CONTEXT_CHANGED): then only
     *               what the context knew is written
     * @param endMode this loop's mode on the closing sample
     */
    static ObjectNode of(TypeResponseContext ctx, TypeRole r, Facts f, String endMode) {
        ObjectNode o = M.createObjectNode();
        o.put("method_id", METHOD_ID);
        o.put("structure_id", ctx.structureId);
        o.put("kind", ctx.kind);
        o.put("role", ctx.role);
        o.put("input", input(ctx.kind, r));
        o.put("own_mode_at_start", f.startMode);
        o.put("own_mode_at_end", endMode);
        o.put("samples", f.samples);
        if (TypeRole.RATIO.equals(ctx.kind)) {
            o.put("model", "INNER");
            o.put("reference", TypeResponseRules.remote(f.startMode) ? "REMOTE" : "LOCAL");
        } else if (TypeRole.SPLIT_RANGE.equals(ctx.kind)) {
            split(o, r, f);
        } else if (TypeRole.OVERRIDE.equals(ctx.kind)) {
            CplmLoopStructure.Membership m = r == null ? null : r.membership;
            if (m != null && m.selector != null) o.put("selector", m.selector);
            if (f.selectedKnown > 0) o.put("selected_share", (double) f.selectedSamples / f.samples);
            else {
                o.putNull("selected_share");
                o.put("reason", TypeResponseRules.REASON_SELECTED_MISSING);
            }
        } else if (TypeRole.FEEDFORWARD.equals(ctx.kind)) {
            o.put("ff_band_pp", TypeDefaults.FF_QUIET_BAND_PCT);
            if (f.ffValues > 0) {
                o.put("ff_moved", TypeResponseRules.feedforwardMoved(f.ffLo, f.ffHi));
                o.put("ff_range_pp", f.ffHi - f.ffLo);
            } else {
                o.putNull("ff_moved");
                o.putNull("ff_range_pp");
                o.put("reason", TypeResponseRules.REASON_FF_MISSING);
            }
        }
        return o;
    }

    private static String input(String kind, TypeRole r) {
        return TypeRole.SPLIT_RANGE.equals(kind) && r != null && r.splitPoints ? "CONTROLLER_OUTPUT" : "OWN_OUTPUT";
    }

    private static void split(ObjectNode o, TypeRole r, Facts f) {
        if (r == null) return;                                        // the role changed under the event: no side judged
        if (!r.splitPoints) {
            o.put("reason", TypeResponseRules.REASON_SPLIT_POINTS_MISSING);
            return;
        }
        o.put("side", f.side == null ? null : f.side.name());
        if (f.holdoutKey != null) o.put("holdout_key", f.holdoutKey); else o.putNull("holdout_key");
        CplmLoopStructure.Membership m = r.membership;
        ObjectNode p = o.putObject("split_points");
        p.put("a_closed_at", m.aClosedAt);
        p.put("a_open_at", m.aOpenAt);
        p.put("b_closed_at", m.bClosedAt);
        p.put("b_open_at", m.bOpenAt);
        p.put("dead_band", SplitRangeRules.deadBand(m));
    }
}
