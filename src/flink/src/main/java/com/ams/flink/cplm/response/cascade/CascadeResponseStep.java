package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.ResponseCapture;
import com.ams.flink.cplm.response.ResponseJobConfig;
import com.ams.flink.cplm.response.event.ResponseEvent;
import com.ams.flink.cplm.structure.CascadeState;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * CHG-290 / CHG-291 (loop types Phase 3): one own sample of a loop through its System Response capture, shared by the live
 * operator ({@code CplmResponseAnalysisJob.ResponseProcessFunction}) and the bounded replay ({@code BoundedResponseReplay}).
 *
 * A loop that is not a cascade member and never was ({@link #applies} false) does not come here: the caller runs today's
 * {@code capture.onSample(s, vpUsable)} unchanged. A member's sample enters the capture with its role's input
 * ({@link CascadeResponseRules}); each event it closes is stamped ({@link CascadeStamp}). A change of role (structure
 * confirmed, ended or re-partnered) while an event is open censors that event CONTEXT_CHANGED: it ran under the other
 * role's rules. A loop that leaves its cascade goes back to the standalone rule and its context is emptied.
 */
public final class CascadeResponseStep {

    /** One closed capture and its cascade stamp (null for an event captured under the standalone rule). */
    public static final class Stamped {
        public final ResponseCapture.Closed closed;
        public final ObjectNode cascade;
        /** The stamp's structure / role / partner; null when not stamped. */
        public final String structureId, role, partnerLoopId;
        /** CHG-365 (loop types Phase 5): a ratio / split range / override / feedforward loop's stamp (TypeStamp); else null. */
        public final ObjectNode structure;
        /** CHG-365: the holdout this event is validated against and leaves (split range: SIDE_A / SIDE_B); null = the loop's own. */
        public final String holdoutKey;

        Stamped(ResponseCapture.Closed closed, ObjectNode cascade, CascadeResponseContext ctx) {
            this(closed, cascade, ctx, null, null);
        }

        private Stamped(ResponseCapture.Closed closed, ObjectNode cascade, CascadeResponseContext ctx, ObjectNode structure, String holdoutKey) {
            this.closed = closed;
            this.cascade = cascade;
            this.structureId = cascade == null ? null : ctx.structureId;
            this.role = cascade == null ? null : ctx.role;
            this.partnerLoopId = cascade == null ? null : ctx.partnerLoopId;
            this.structure = structure;
            this.holdoutKey = holdoutKey;
        }

        /** CHG-365: an event of a Phase 5 structure loop (TypeResponseStep); {@code structure} null = captured under the standalone rule. */
        static Stamped typed(ResponseCapture.Closed closed, ObjectNode structure, String holdoutKey) {
            return new Stamped(closed, null, null, structure, holdoutKey);
        }
    }

    private CascadeResponseStep() {
    }

    /** True when the sample's loop is a cascade member now, or was one (its context still names a role). */
    public static boolean applies(CplmNormalizedSample s, CascadeResponseContext ctx) {
        return CascadeRole.of(s) != null || (ctx != null && ctx.signature != null);
    }

    /** Today's path: every closed capture unstamped. */
    public static List<Stamped> unstamped(List<ResponseCapture.Closed> closed) {
        if (closed.isEmpty()) return Collections.emptyList();
        List<Stamped> out = new ArrayList<>(closed.size());
        for (ResponseCapture.Closed c : closed) out.add(new Stamped(c, null, null));
        return out;
    }

    /**
     * One own sample of a (former) cascade member. {@code ctx} is updated in place (its signature null afterwards = the loop is
     * no member any more: the caller clears the state); {@code partner} may be null (no partner sample: the cascade state is
     * UNKNOWN, a master captures nothing).
     */
    public static List<Stamped> onSample(ResponseCapture c, CplmNormalizedSample s, boolean vpUsable, PartnerTrack partner,
                                         CascadeResponseContext ctx, ResponseJobConfig cfg) {
        CascadeRole r = CascadeRole.of(s);
        double tS = s.eventTsMs / 1000.0;
        List<Stamped> out = new ArrayList<>();
        String sig = r == null ? null : r.signature();
        if (!java.util.Objects.equals(ctx.signature, sig)) {
            // the role changed under an open event: it ran under the other rules (its stamp names the role it ran under;
            // an event opened under the standalone rule stays unstamped)
            for (ResponseCapture.Closed x : c.onContextChanged(tS)) {
                if (ctx.signature == null) {
                    out.add(new Stamped(x, null, ctx));
                    continue;
                }
                boolean followed = x.event.eventId.equals(ctx.openEventId);
                out.add(new Stamped(x, CascadeStamp.of(ctx, followed, s.mode, null, CascadeState.UNKNOWN.name()), ctx));
            }
            ctx.forgetEvent();
            ctx.signature = null;
            c.setCommandPath(CascadeResponseRules.COMMAND_PATH_DEFAULT);
        }
        if (r == null) {
            out.addAll(unstamped(c.onSample(s, vpUsable)));
            return out;
        }
        ctx.runAs(r);
        out.addAll(lateCensor(c, ctx));                                     // CHG-447: a late partner copy showed it open
        ResponseEvent before = c.machine().open();
        boolean following = before != null && before.eventId.equals(ctx.openEventId);
        String partnerMode = partner == null ? null : partner.modeAt(r.partnerLoopId, s.eventTsMs);
        // CHG-447 (lab run 7, 20 Dec): while a master event is open, a missing / too-old slave sample is not evidence that the
        // cascade opened (the job reads the master's partition ahead of the slave's while catching up): the last known slave
        // mode holds, else the one the event opened under. Only a slave mode actually seen not closed censors it; opening an
        // event still needs the slave seen within the age limit (unknown = no event, as before).
        boolean held = partnerMode == null && following && r.master();
        if (held) {
            String last = partner == null ? null : partner.lastModeAt(r.partnerLoopId, s.eventTsMs);
            partnerMode = last != null ? last : ctx.startPartnerMode;
        }
        CascadeState st = CascadeResponseRules.state(r, s.mode, partnerMode);
        RoleInput in = CascadeResponseRules.input(r, s.mode, partnerMode, cfg);
        if (following) {
            ctx.samples++;
            if (st == CascadeState.CLOSED) ctx.closedSamples++;
            if (held) ctx.heldSamples++;
        }
        for (ResponseCapture.Closed x : c.onSample(s, vpUsable, in)) {
            boolean followed = x.event.eventId.equals(ctx.openEventId);
            out.add(new Stamped(x, CascadeStamp.of(ctx, followed, s.mode, partnerMode, st.name(), held), ctx));
            if (followed) ctx.forgetEvent();
        }
        ctx.lastOwnTsMs = Math.max(ctx.lastOwnTsMs, s.eventTsMs);
        ResponseEvent open = c.machine().open();
        if (open != null && !open.eventId.equals(ctx.openEventId)) {
            // a fresh event opens only on a CLOSED state seen within the age limit; one that supersedes the held event (the same
            // set-point chain, ResponseCapture.supersedeOnChange) carries the held state on
            ctx.start(open.eventId, s.eventTsMs, s.mode, partnerMode, st.name(), st == CascadeState.CLOSED, held);
        }
        return out;
    }

    /**
     * CHG-447: a partner copy on this loop's key (the live operator calls this after adding it to the {@link PartnerTrack}). A
     * copy that arrives late - at or before this master's newest own sample, inside its open event - and shows the cascade not
     * closed is what the master would have censored on had it come in time: it is kept on {@code ctx} and the next own sample
     * censors the event CASCADE_NOT_CLOSED at the copy's instant, if it is still open. True when {@code ctx} changed.
     */
    public static boolean onPartnerSample(CplmNormalizedSample p, CascadeResponseContext ctx) {
        if (p == null || p.mode == null || ctx == null || !ctx.master() || ctx.openEventId == null) return false;
        if (!p.loopId.equals(ctx.partnerLoopId)) return false;
        long tp = p.eventTsMs;
        if (tp <= ctx.startTsMs || tp > ctx.lastOwnTsMs) return false;     // not inside the event, or in time (the next own sample reads it)
        if (ctx.lateNotClosedTsMs > 0 && ctx.lateNotClosedTsMs <= tp) return false;   // an earlier one is waiting
        if (CascadeState.of(p.mode, ctx.startOwnMode) == CascadeState.CLOSED) return false;
        ctx.lateNotClosedTsMs = tp;
        ctx.lateNotClosedMode = p.mode;
        return true;
    }

    /** CHG-447: the open event censored CASCADE_NOT_CLOSED at a late partner copy's instant ({@link #onPartnerSample}). */
    private static List<Stamped> lateCensor(ResponseCapture c, CascadeResponseContext ctx) {
        if (ctx.lateNotClosedTsMs <= 0) return Collections.emptyList();
        long at = ctx.lateNotClosedTsMs;
        String partnerMode = ctx.lateNotClosedMode;
        ctx.clearLate();
        ResponseEvent open = c.machine().open();
        if (open == null || !open.eventId.equals(ctx.openEventId)) return Collections.emptyList();
        // the master's own mode there: the event stayed open up to now, so it was the one it opened under (or as CLOSED)
        String own = ctx.startOwnMode;
        String st = CascadeState.of(partnerMode, own).name();
        List<Stamped> out = new ArrayList<>();
        for (ResponseCapture.Closed x : c.onCascadeNotClosed(at / 1000.0)) {
            out.add(new Stamped(x, CascadeStamp.of(ctx, x.event.eventId.equals(ctx.openEventId), own, partnerMode, st, false), ctx));
        }
        ctx.forgetEvent();
        return out;
    }
}
