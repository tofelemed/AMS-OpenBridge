package com.ams.flink.cplm.health;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.io.Serializable;

/**
 * CHG-302 (H2.3): how one health lane (a loop signal's device, or a cascade partner's) stood over ONE window - the share
 * of the window under each state, so a short fault is weighed by its duration instead of the newest value deciding
 * the whole window. Shares add up to 1 (window length); time before the link existed is {@link #unlinked}.
 */
public final class LaneShare implements Serializable {
    private static final long serialVersionUID = 1L;

    public String laneKey = "";
    public String signalRole = "";
    public String linkKind = "";
    public String partnerLoopId;
    public String deviceId = "";
    /** F / measurement not valid (INELIGIBLE for every use). */
    public double fail;
    /** C function check (INELIGIBLE for learning, LIMITED for description). */
    public double functionCheck;
    /** S, stale, offline, unknown impact (LIMITED). */
    public double limited;
    /** Linked device that never reported (or no state yet): never healthy. */
    public double notChecked;
    /** M maintenance with a valid measurement: a note. */
    public double note;
    /** Code 30 "No comm" (a mark on top of the last real state). */
    public double noComm;
    public double healthy;
    public double unlinked;
    /** The reason of the worst state seen in the window (F_AFFECTS_SIGNAL, S_DEGRADED, ...). */
    public String worstReason = "";

    public LaneShare() {}

    /** Linked for some part of the window. */
    public boolean linked() {
        return unlinked < 1.0 - 1e-9;
    }

    /** Not healthy for a reason that limits a claim (fail, function check, limited). */
    public double bad() {
        return fail + functionCheck + limited;
    }

    public boolean partner() {
        return signalRole.startsWith("PARTNER_");
    }

    /** A transmitter lane: the main device of PV, or a partner's PV. */
    public boolean transmitter() {
        return "PV".equals(signalRole) && "PRIMARY".equals(linkKind);
    }

    /** A valve positioner lane on this loop: VP or OP with the main device or the positioner kind. */
    public boolean positioner() {
        return ("VP".equals(signalRole) || "OP".equals(signalRole))
                && ("PRIMARY".equals(linkKind) || "VALVE_POSITIONER".equals(linkKind));
    }

    public ObjectNode toJson(ObjectNode n) {
        n.put("signal_role", signalRole);
        n.put("link_kind", linkKind);
        if (partnerLoopId == null) n.putNull("partner_loop_id"); else n.put("partner_loop_id", partnerLoopId);
        n.put("device_id", deviceId);
        n.put("fail_share", round(fail));
        n.put("function_check_share", round(functionCheck));
        n.put("limited_share", round(limited));
        n.put("not_checked_share", round(notChecked));
        n.put("note_share", round(note));
        n.put("no_comm_share", round(noComm));
        n.put("healthy_share", round(healthy));
        n.put("unlinked_share", round(unlinked));
        n.put("worst_reason", worstReason);
        return n;
    }

    static double round(double v) {
        return Math.round(v * 10_000.0) / 10_000.0;
    }
}
