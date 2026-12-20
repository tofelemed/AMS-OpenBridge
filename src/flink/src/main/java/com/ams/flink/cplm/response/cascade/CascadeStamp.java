package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.structure.CompoundMode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

/**
 * CHG-291 (loop types Phase 3, item 3.2): the {@code cascade} object on every System Response result of a cascade member -
 * both loops' modes and the cascade state when the event opened and when it closed, the share of its samples with the
 * cascade CLOSED, the role, the partner and which model the event feeds (INNER for the slave, OUTER for the master). A
 * standalone loop's result has no such object (G12Result writes the key only when it is set).
 */
public final class CascadeStamp {
    public static final String METHOD_ID = "cascade-response/v1";
    private static final ObjectMapper M = new ObjectMapper();

    private CascadeStamp() {
    }

    /**
     * @param ctx       the role the event ran under, and its start when {@code followed} (else the event opened and closed on
     *                  this sample, which is then its start too)
     * @param endOwn    this loop's mode on the closing sample; {@code endPartner} the partner's (null = unknown)
     */
    static ObjectNode of(CascadeResponseContext ctx, boolean followed, String endOwn, String endPartner, String endState) {
        return of(ctx, followed, endOwn, endPartner, endState, false);
    }

    /**
     * CHG-447: {@code heldAtEnd} - the closing sample's partner mode was held (no partner sample within the age limit). An event
     * with held samples says how many ({@code partner_held_samples}, part of {@code closed_share} when the held state was
     * CLOSED) and whether its end was held; an event without any has neither key, as before.
     */
    static ObjectNode of(CascadeResponseContext ctx, boolean followed, String endOwn, String endPartner, String endState,
                         boolean heldAtEnd) {
        ObjectNode o = M.createObjectNode();
        o.put("method_id", METHOD_ID);
        o.put("structure_id", ctx.structureId);
        o.put("role", ctx.role);
        o.put("partner_loop_id", ctx.partnerLoopId);
        o.put("model", ctx.master() ? "OUTER" : "INNER");
        o.put("input", ctx.master() ? "MASTER_OP_AS_SLAVE_SP" : "OWN_OUTPUT");
        String startOwn = followed ? ctx.startOwnMode : endOwn;
        String startPartner = followed ? ctx.startPartnerMode : endPartner;
        String startState = followed ? ctx.startState : endState;
        if (!ctx.master()) o.put("reference", remote(startOwn) ? "REMOTE" : "LOCAL");
        o.put("own_mode_at_start", startOwn);
        o.put("partner_mode_at_start", startPartner);
        o.put("state_at_start", startState);
        o.put("own_mode_at_end", endOwn);
        o.put("partner_mode_at_end", endPartner);
        o.put("state_at_end", endState);
        int n = followed ? ctx.samples : 1;
        int closed = followed ? ctx.closedSamples : ("CLOSED".equals(endState) ? 1 : 0);
        o.put("samples", n);
        if (n > 0) o.put("closed_share", (double) closed / n); else o.putNull("closed_share");
        if (followed && ctx.heldSamples > 0) {
            o.put("partner_held_samples", ctx.heldSamples);
            o.put("partner_held_at_end", heldAtEnd);
        }
        return o;
    }

    /** The slave's reference at the start: REMOTE in CAS / RCAS (the master's output), else LOCAL (its own SP). */
    static boolean remote(String ownMode) {
        CompoundMode.Word w = CompoundMode.actual(ownMode);
        return w == CompoundMode.Word.CAS || w == CompoundMode.Word.RCAS;
    }
}
