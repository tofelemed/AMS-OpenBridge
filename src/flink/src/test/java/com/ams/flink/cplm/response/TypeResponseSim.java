package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.contract.RoleObservation;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.util.ArrayList;
import java.util.List;
import java.util.function.Consumer;
import java.util.function.IntToDoubleFunction;

/**
 * CHG-365 (loop types Phase 5, item 5.6) test support: Phase 5 structures, member signals on a sample, and the comparison of
 * a structure loop's results with the same samples' standalone results without the {@code structure} stamp.
 */
final class TypeResponseSim {
    static final ObjectMapper M = new ObjectMapper();

    private TypeResponseSim() {
    }

    /** A structure with one membership of {@code kind} / {@code role}; {@code settings} sets its Phase 5 settings. */
    static CplmLoopStructure structure(String kind, String role, Consumer<CplmLoopStructure.Membership> settings) {
        CplmLoopStructure st = new CplmLoopStructure();
        st.version = 1;
        CplmLoopStructure.Membership m = new CplmLoopStructure.Membership();
        m.structureId = "55555555-5555-5555-5555-555555555555";
        m.kind = kind;
        m.role = role;
        m.outputDrives = "VALVE";
        m.partners = new CplmLoopStructure.Partner[0];
        if (settings != null) settings.accept(m);
        st.memberships = new CplmLoopStructure.Membership[] {m};
        return st;
    }

    static List<CplmNormalizedSample> withStructure(List<CplmNormalizedSample> in, CplmLoopStructure st) {
        for (CplmNormalizedSample s : in) s.loopStructure = st;
        return in;
    }

    /** A GOOD, fresh member signal on the sample (TupleCodec puts them on the role map the same way). */
    static void signal(CplmNormalizedSample s, String role, double value) {
        RoleObservation o = new RoleObservation();
        o.role = role;
        o.value = value;
        o.quality = "GOOD";
        o.sampleTsMs = s.eventTsMs;
        s.roles.put(role, o);
    }

    /** The signal on every sample, its value per second of the run ({@code NaN} = not sent on that sample). */
    static List<CplmNormalizedSample> withSignal(List<CplmNormalizedSample> in, String role, IntToDoubleFunction valueAtS) {
        for (int i = 0; i < in.size(); i++) {
            double v = valueAtS.applyAsDouble(i);
            if (!Double.isNaN(v)) signal(in.get(i), role, v);
        }
        return in;
    }

    static List<JsonNode> parse(List<String> json) throws Exception {
        List<JsonNode> out = new ArrayList<>();
        for (String j : json) out.add(M.readTree(j));
        return out;
    }

    /** The records without the {@code structure} object (to compare a structure loop with today's standalone output). */
    static List<String> withoutStamp(List<String> json) throws Exception {
        List<String> out = new ArrayList<>();
        for (String j : json) {
            JsonNode n = M.readTree(j);
            if (n.isObject()) ((ObjectNode) n).remove("structure");
            out.add(M.writeValueAsString(n));
        }
        return out;
    }

    static String censor(JsonNode r) {
        return r.path("subgates").path("B").path("outputs").path("censor_reason").asText();
    }

    static String eventType(JsonNode r) {
        return r.path("subgates").path("B").path("outputs").path("event_type").asText();
    }

    /**
     * A flow loop (the standalone sim's process and controller) whose set point follows {@code spAtS}; always AUT. Each step of
     * at least 5 % gives one response event.
     */
    static List<CplmNormalizedSample> steps(String loopId, int seconds, IntToDoubleFunction spAtS) {
        double sp0 = spAtS.applyAsDouble(0);
        LoopSim.Pi p = new LoopSim.Pi(1.0, 25, 4, 0.8, 30, sp0);
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (int t = 0; t < seconds; t++) {
            double sp = spAtS.applyAsDouble(t);
            p.step(sp, true, Double.NaN);
            out.add(LoopSim.sample(loopId, "FIC", LoopSim.T0_MS + t * 1000L, p.y, sp, p.u, "AUT"));
        }
        return out;
    }
}
