package com.ams.flink.cplm.ondemand;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.replay.IotDbBoundedSource;
import com.ams.flink.cplm.structure.PairContext;

import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * CHG-347 (loop types Phase 4, item 4.4): the cascade context of one on-demand evaluation (the Window Inspector's
 * "evaluate this window") - the request's structures and the partner's historian samples of the same support. Null when
 * the request carries no structures for the loop and names no partner (every standalone loop), so the evaluation stays
 * exactly as before.
 */
final class OnDemandPairs {
    private OnDemandPairs() {
    }

    static PairContext context(EvaluationRequest r, CplmDynamicsParameterSetSupport.Lookup lookup, EvaluationSources.Historian historian,
                               OnDemandEvaluationFunction.Settings settings) throws Exception {
        if (r.structures == null || r.structures.isEmpty()) return null;
        Set<String> partners = r.structures.partners(r.loopId, r.fromMs, r.toMs, lookup);
        if (partners.isEmpty() && !r.structures.lists(r.loopId)) return null;
        Map<String, List<CplmNormalizedSample>> samples = new LinkedHashMap<>();
        for (String p : partners) {
            EvaluationRequest.ContextLoop c = r.contextLoops.get(p);
            String device = c != null && c.iotdbDevice != null ? c.iotdbDevice : IotDbBoundedSource.devicePathFor(settings.loopRootPrefix, p);
            List<CplmNormalizedSample> read = historian.read(device, p, c == null ? null : c.loopType, r.fromMs, r.toMs, settings.maxRows);
            if (c != null) {
                for (CplmNormalizedSample s : read) {               // what the partner's live tuples carry (the historian does not)
                    if (s.site == null || s.site.isEmpty()) s.site = c.site;
                    if (s.assetUuid == null || s.assetUuid.isEmpty()) s.assetUuid = c.assetUuid;
                    if (s.gridSeconds <= 0 && c.gridSeconds > 0) s.gridSeconds = c.gridSeconds;
                }
            }
            samples.put(p, read);
        }
        return new PairContext(r.structures, lookup, samples);
    }
}
