package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.ResponseCapture;
import com.ams.flink.cplm.response.ResponseJobConfig;
import com.ams.flink.cplm.response.event.ResponseEvent;

import java.util.ArrayList;
import java.util.List;
import java.util.Objects;

/**
 * CHG-365 (loop types Phase 5, item 5.6): one own sample of a ratio slave, split-range controller, override candidate or
 * feedforward controlled loop through its System Response capture, next to {@link CascadeResponseStep} and shared the same way
 * by the live operator and the bounded replay. Every signal it reads is on the loop's own sample (member signals), so no
 * partner track or fan-out is needed and the replay decides exactly as live.
 *
 * A loop that has no such role and never had one ({@link #applies} false) does not come here (today's path); a loop that is
 * also a cascade member takes the cascade path ({@link TypeRole#of} is null for it). The sample enters the capture with the
 * kind's input ({@link TypeResponseRules#input}; null = the standalone rule); each event it closes is judged (split side,
 * feedforward moved) and stamped ({@link TypeStamp}). A role change while an event is open censors it CONTEXT_CHANGED, as
 * for a cascade.
 */
public final class TypeResponseStep {

    private TypeResponseStep() {
    }

    /** True when the sample's loop has a judged Phase 5 role now (and is no cascade member), or had one (its context). */
    public static boolean applies(CplmNormalizedSample s, TypeResponseContext ctx) {
        return TypeRole.of(s) != null || (ctx != null && ctx.signature != null);
    }

    /**
     * One own sample of a (former) Phase 5 structure loop. {@code ctx} is updated in place (its signature null afterwards = the
     * loop has no such role any more: the caller clears the state, side holdouts included).
     */
    public static List<CascadeResponseStep.Stamped> onSample(ResponseCapture c, CplmNormalizedSample s, boolean vpUsable,
                                                             TypeResponseContext ctx, ResponseJobConfig cfg) {
        TypeRole r = TypeRole.of(s);
        double tS = s.eventTsMs / 1000.0;
        List<CascadeResponseStep.Stamped> out = new ArrayList<>();
        String sig = r == null ? null : r.signature();
        if (!Objects.equals(ctx.signature, sig)) {
            // the role changed under an open event: it ran under the other rules (stamped with the role it ran under)
            for (ResponseCapture.Closed x : c.onContextChanged(tS)) {
                if (ctx.signature == null) {
                    out.add(CascadeResponseStep.Stamped.typed(x, null, null));
                    continue;
                }
                TypeStamp.Facts f = facts(ctx, x, x.event.eventId.equals(ctx.openEventId), s.mode, cfg);
                out.add(CascadeResponseStep.Stamped.typed(x, TypeStamp.of(ctx, null, f, s.mode), null));
            }
            ctx.forgetEvent();
            ctx.clearRing();
            ctx.signature = null;
        }
        if (r == null) {
            for (ResponseCapture.Closed x : c.onSample(s, vpUsable)) out.add(CascadeResponseStep.Stamped.typed(x, null, null));
            return out;
        }
        ctx.runAs(r);
        Double sel = r.override() ? TypeResponseRules.selectedFlag(s) : null;
        double ff = r.feedforward() ? TypeResponseRules.feedforwardPart(s) : Double.NaN;
        if (r.feedforward()) ctx.noteFf(tS, ff);
        ResponseEvent before = c.machine().open();
        if (before != null && before.eventId.equals(ctx.openEventId)) ctx.count(sel, ff);
        RoleInput in = TypeResponseRules.input(r, s, cfg);
        List<ResponseCapture.Closed> closed = in == null ? c.onSample(s, vpUsable) : c.onSample(s, vpUsable, in);
        for (ResponseCapture.Closed x : closed) {
            boolean followed = x.event.eventId.equals(ctx.openEventId);
            TypeStamp.Facts f = facts(ctx, x, followed, s.mode, cfg);
            judge(r, x, f);
            out.add(CascadeResponseStep.Stamped.typed(x, TypeStamp.of(ctx, r, f, s.mode), f.holdoutKey));
            if (followed) ctx.forgetEvent();
        }
        ResponseEvent open = c.machine().open();
        if (open != null && !open.eventId.equals(ctx.openEventId)) {
            ctx.start(open.eventId, s.eventTsMs, s.mode, sel, open.t0Ms / 1000.0 - cfg.preSupportS, tS);
        }
        return out;
    }

    /**
     * What the stamp reports of a closed event: the followed event's counts and feedforward range; an event that opened and
     * closed on this sample has the sample alone and the feedforward values over its dataset.
     */
    static TypeStamp.Facts facts(TypeResponseContext ctx, ResponseCapture.Closed x, boolean followed, String mode,
                                 ResponseJobConfig cfg) {
        TypeStamp.Facts f = new TypeStamp.Facts();
        if (followed) {
            f.startMode = ctx.startOwnMode;
            f.samples = ctx.samples;
            f.selectedKnown = ctx.selectedKnown;
            f.selectedSamples = ctx.selectedSamples;
            f.ffLo = ctx.ffLo;
            f.ffHi = ctx.ffHi;
            f.ffValues = ctx.ffValues;
            return f;
        }
        f.startMode = mode;
        f.samples = 1;
        double from = x.data.size() > 0 ? x.data.t[0] : x.event.t0Ms / 1000.0 - cfg.preSupportS;
        double[] range = ctx.ringRange(from, x.event.tEndMs / 1000.0);
        f.ffLo = range[0];
        f.ffHi = range[1];
        f.ffValues = (int) range[2];
        return f;
    }

    /** The kind's decision at the close: split side (censor CROSSED / AT_SPLIT, else the side's holdout), feedforward moved. */
    static void judge(TypeRole r, ResponseCapture.Closed x, TypeStamp.Facts f) {
        if (r.split() && r.moreThanTwoValves) {
            TypeResponseRules.censorCompleted(x, SplitRangeSides.CENSOR_MORE_VALVES);
        } else if (r.split() && r.splitPoints) {
            f.side = TypeResponseRules.eventSide(r, x.data);
            if (f.side == SplitRangeSides.Side.CROSSED) TypeResponseRules.censorCompleted(x, SplitRangeSides.CENSOR_CROSSED);
            else if (f.side == SplitRangeSides.Side.AT_SPLIT) TypeResponseRules.censorCompleted(x, TypeResponseRules.CENSOR_AT_SPLIT);
            else if (f.side == SplitRangeSides.Side.OVERLAP) TypeResponseRules.censorCompleted(x, SplitRangeSides.CENSOR_OVERLAP);
            else f.holdoutKey = SplitRangeSides.holdoutKey(f.side);
        } else if (r.feedforward() && f.ffValues > 0 && TypeResponseRules.feedforwardMoved(f.ffLo, f.ffHi)) {
            TypeResponseRules.censorCompleted(x, FeedforwardInput.CENSOR_MOVED);
        }
    }
}
