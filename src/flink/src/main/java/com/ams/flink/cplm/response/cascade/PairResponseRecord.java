package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.identity.BuildIdentity;
import com.ams.flink.cplm.identity.RunIdentity;
import com.ams.flink.cplm.structure.RoleDefaults;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

/**
 * CHG-292 (loop types Phase 3, item 3.4): the cascade pair record the Response job sends next to its G12 results, on the
 * same results topic keyed by the master loop: the two models it compared and the model-based speed ratio. cplm-api
 * (CHG-293) stores it in {@code analytics.cascade_response_pair} and puts the newest one on both members' structure
 * envelope (CHG-294), from where the Long job's cause rule 6 reads it. Contract v1 (record_kind CASCADE_PAIR_RESPONSE).
 */
public final class PairResponseRecord {
    public static final String RECORD_KIND = "CASCADE_PAIR_RESPONSE";
    public static final String METHOD_ID = "cascade-pair-response/v1";
    private static final ObjectMapper M = new ObjectMapper();

    private PairResponseRecord() {
    }

    /** Deterministic: the same structure and the same two events name the same record on every run. */
    public static String id(String structureId, PairModelNote inner, PairModelNote outer) {
        return RunIdentity.uuidV5(RunIdentity.NAMESPACE, "cascade-pair|" + structureId + "|" + (inner == null ? "-" : inner.eventId)
                + "|" + (outer == null ? "-" : outer.eventId)).toString();
    }

    public static String toJson(String structureId, PairModelNote inner, PairModelNote outer, SpeedRatio r) {
        ObjectNode n = M.createObjectNode();
        String master = outer != null ? outer.loopId : inner != null ? inner.partnerLoopId : null;
        String slave = inner != null ? inner.loopId : outer != null ? outer.partnerLoopId : null;
        n.put("record_kind", RECORD_KIND);
        n.put("method_id", METHOD_ID);
        n.put("contract_version", "v1");
        n.put("pair_record_id", id(structureId, inner, outer));
        n.put("structure_id", structureId);
        n.put("loop_id", master);
        n.put("master_loop_id", master);
        n.put("slave_loop_id", slave);
        num(n, "speed_ratio", r.ratio);
        n.put("speed_ratio_state", r.state);
        n.put("speed_ratio_reason", r.reason);
        n.put("speed_ratio_basis", "MODEL");
        num(n, "ratio_lower_bound", r.lowerBound);
        model(n, "inner", inner, r.innerTimeS, r.innerBasis);
        model(n, "outer", outer, r.outerTimeS, r.outerBasis);
        ObjectNode th = n.putObject("thresholds");
        th.put("good", RoleDefaults.SPEED_RATIO_GOOD);
        th.put("preferred", RoleDefaults.SPEED_RATIO_PREFERRED);
        th.put("poor_max", RoleDefaults.SPEED_RATIO_POOR_MAX);
        n.put("computed_at_ms", Math.max(inner == null ? 0 : inner.tEndMs, outer == null ? 0 : outer.tEndMs));
        n.put("purpose", "LIVE");
        BuildIdentity id = BuildIdentity.current();
        n.put("sourceCommit", id.sourceCommit);
        n.put("jarSha256", id.jarSha256);
        return n.toString();
    }

    private static void model(ObjectNode n, String key, PairModelNote m, double effectiveS, String basis) {
        if (m == null) {
            n.putNull(key);
            return;
        }
        ObjectNode o = n.putObject(key);
        o.put("loop_id", m.loopId);
        o.put("event_id", m.eventId);
        o.put("method_run_id", m.methodRunId);
        o.put("model_state", m.modelState);
        o.put("family", m.family);
        o.put("path_id", m.pathId);                                              // CHG-446: which kind of model (R02 G04)
        if (m.fasterThanSamples) o.put("faster_than_samples", true);            // CHG-446: no model, too fast for the samples
        num(o, "dead_time_s", m.deadTimeS);
        num(o, "time_constant_s", m.timeConstantS);
        num(o, "effective_time_s", effectiveS);
        o.put("effective_time_basis", basis);
        num(o, "sample_grid_s", m.sampleGridS);
        o.put("t0_ms", m.t0Ms);
        o.put("t_end_ms", m.tEndMs);
    }

    private static void num(ObjectNode o, String k, double v) {
        if (Double.isFinite(v)) o.put(k, v); else o.putNull(k);
    }
}
