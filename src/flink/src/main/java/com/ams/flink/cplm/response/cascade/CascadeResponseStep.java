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
        String partnerMode = partner == null ? null : partner.modeAt(r.partnerLoopId, s.eventTsMs);
        CascadeState st = CascadeResponseRules.state(r, s.mode, partnerMode);
        RoleInput in = CascadeResponseRules.input(r, s.mode, partnerMode, cfg);
        ResponseEvent before = c.machine().open();
        if (before != null && before.eventId.equals(ctx.openEventId)) {
            ctx.samples++;
            if (st == CascadeState.CLOSED) ctx.closedSamples++;
        }
        for (ResponseCapture.Closed x : c.onSample(s, vpUsable, in)) {
            boolean followed = x.event.eventId.equals(ctx.openEventId);
            out.add(new Stamped(x, CascadeStamp.of(ctx, followed, s.mode, partnerMode, st.name()), ctx));
            if (followed) ctx.forgetEvent();
        }
        ResponseEvent open = c.machine().open();
        if (open != null && !open.eventId.equals(ctx.openEventId)) {
            ctx.start(open.eventId, s.eventTsMs, s.mode, partnerMode, st.name(), st == CascadeState.CLOSED);
        }
        return out;
    }
}
