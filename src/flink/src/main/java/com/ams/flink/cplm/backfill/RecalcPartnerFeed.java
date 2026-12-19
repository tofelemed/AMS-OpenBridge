package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.ondemand.EvaluationSources;
import com.ams.flink.cplm.response.cascade.CascadeRole;

import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.List;
import java.util.Map;

/**
 * CHG-346 (loop types Phase 4, item 4.3): what the live Response job's partner fan-out would have delivered to one
 * loop's key over the recalculation's response range - the cascade partner's samples of the warm-up and of the walk's
 * range, each while the PARTNER's structure at its time names this loop (the fan-out routes by the sample's own structure,
 * CascadePartnerFanout), as peer copies, in time order. The loop's own warm-up samples get the structure valid at their
 * time too (the walk stamps the rest), so an event open at read-from does not see a role change there.
 *
 * Empty - the response replay exactly as before Phase 4 - for every loop that was in no cascade in the range.
 */
final class RecalcPartnerFeed {
    private RecalcPartnerFeed() {
    }

    static List<CplmNormalizedSample> of(RecalcPlan plan, EvaluationSources.Historian historian, String loopId, RecalcWalk.Inputs in,
                                         List<CplmNormalizedSample> ownWarmup, CplmDynamicsParameterSetSupport.Lookup lookup) throws Exception {
        if (in.structureAt == null) return Collections.emptyList();
        for (CplmNormalizedSample s : ownWarmup) s.loopStructure = in.structureAt.at(loopId, s.eventTsMs);
        List<CplmNormalizedSample> out = new ArrayList<>();
        for (Map.Entry<String, List<CplmNormalizedSample>> e : in.partners.entrySet()) {
            String partner = e.getKey();
            List<CplmNormalizedSample> all = new ArrayList<>();
            if (plan.responseWarmupMs > 0) {
                long from = plan.responseReadFromMs();
                all.addAll(RecalcLoopFn.stampPartner(plan, partner, historian.read(plan.deviceOf(partner), partner,
                        plan.loopTypeOf(partner), from, plan.readFromMs, RecalcPlan.rowLimit(from, plan.readFromMs))));
            }
            all.addAll(e.getValue());
            for (CplmNormalizedSample s : RecalcWalk.memory(all, 0)) {
                com.ams.flink.cplm.CplmLoopStructure st = plan.structures.at(partner, s.eventTsMs, lookup);
                CascadeRole r = CascadeRole.of(st);
                if (r == null || !loopId.equals(r.partnerLoopId)) continue;
                CplmNormalizedSample copy = s.peerCopy(loopId);
                copy.loopStructure = st;                    // the copy carries the partner's own structure, as live
                out.add(copy);
            }
        }
        out.sort(Comparator.comparingLong(x -> x.eventTsMs));
        return out;
    }
}
