package com.ams.flink.cplm;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

/**
 * CHG-268 (loop types Phase 2, item 2.5): fills a cascade membership's scales from the members' registry ranges
 * ({@code <loop>:cplm.loop.engineering}, the same attribute the profile reads its declared PV / OP range from):
 * the slave's SP range = its PV range (owner decision 18 Dec: CENTUM standard, master output range = slave SP range),
 * the master's and the slave's output ranges. Read from the same broadcast state for both members, so the master's and
 * the slave's structure carry the same numbers. A range is used only when both ends are declared and high > low.
 */
public final class CascadeScales {
    private static final ObjectMapper MAPPER = new ObjectMapper();

    private CascadeScales() {
    }

    public static void fill(String loopId, CplmLoopStructure s, CplmDynamicsParameterSetSupport.Lookup lookup) {
        if (s == null || s.memberships == null || lookup == null) return;
        for (CplmLoopStructure.Membership m : s.memberships) {
            if (m != null && "RATIO".equals(m.kind)) ratio(loopId, m, lookup);
            if (m == null || !"CASCADE".equals(m.kind)) continue;
            String master = null, slave = null;
            if ("MASTER".equals(m.role)) master = loopId;
            if ("SLAVE".equals(m.role)) slave = loopId;
            for (CplmLoopStructure.Partner p : m.partners) {
                if (p == null) continue;
                if (master == null && "MASTER".equals(p.role)) master = p.loopId;
                if (slave == null && "SLAVE".equals(p.role)) slave = p.loopId;
            }
            double[] sp = range(slave, lookup, "pvEngMin", "pvEngMax");
            double[] mo = range(master, lookup, "opEngMin", "opEngMax");
            double[] so = range(slave, lookup, "opEngMin", "opEngMax");
            if (sp != null) { m.slaveSpLow = sp[0]; m.slaveSpHigh = sp[1]; }
            if (mo != null) { m.masterOpLow = mo[0]; m.masterOpHigh = mo[1]; }
            if (so != null) { m.slaveOpLow = so[0]; m.slaveOpHigh = so[1]; }
        }
    }

    /** CHG-359 (loop types Phase 5): a ratio's slave span (the ratio slave's PV range) and the wild flow span (first WILD_FLOW loop). */
    static void ratio(String loopId, CplmLoopStructure.Membership m, CplmDynamicsParameterSetSupport.Lookup lookup) {
        String slave = "RATIO_SLAVE".equals(m.role) ? loopId : null, wild = "WILD_FLOW".equals(m.role) ? loopId : null;
        for (CplmLoopStructure.Partner p : m.partners) {
            if (p == null) continue;
            if (slave == null && "RATIO_SLAVE".equals(p.role)) slave = p.loopId;
            if (wild == null && "WILD_FLOW".equals(p.role)) wild = p.loopId;
        }
        double[] sp = range(slave, lookup, "pvEngMin", "pvEngMax");
        double[] wf = range(wild, lookup, "pvEngMin", "pvEngMax");
        if (sp != null) { m.slaveSpLow = sp[0]; m.slaveSpHigh = sp[1]; }
        if (wf != null) { m.wildFlowLow = wf[0]; m.wildFlowHigh = wf[1]; }
    }

    /** {low, high} of one loop's declared range; null when absent, unreadable or not increasing. Never throws. */
    static double[] range(String loopId, CplmDynamicsParameterSetSupport.Lookup lookup, String lowKey, String highKey) {
        if (loopId == null) return null;
        try {
            String eng = lookup.get(loopId + ":" + CplmDynamicsParameterSetSupport.ATTR_ENGINEERING);
            if (eng == null) eng = lookup.get(CplmDynamicsParameterSetSupport.ATTR_ENGINEERING + ":" + loopId);
            if (eng == null || eng.isBlank()) return null;
            JsonNode n = MAPPER.readTree(eng);
            if (n != null && n.isTextual()) n = MAPPER.readTree(n.asText());
            if (n == null || !n.path(lowKey).isNumber() || !n.path(highKey).isNumber()) return null;
            double lo = n.path(lowKey).asDouble(), hi = n.path(highKey).asDouble();
            return Double.isFinite(lo) && Double.isFinite(hi) && hi - lo > 1e-12 ? new double[]{lo, hi} : null;
        } catch (Exception e) {
            return null;
        }
    }
}
