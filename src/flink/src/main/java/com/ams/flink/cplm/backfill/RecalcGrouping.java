package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmPeerFanoutSupport;
import org.apache.flink.api.java.functions.KeySelector;

import java.io.Serializable;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;

/**
 * CHG-239 (Task 3.6): which loops of a run must share a subtask so {@link RecalcSeriesCache} can serve a peer read from the
 * loop that read it. The connected components of the run's loops over the registry's peer links
 * ({@link CplmPeerFanoutSupport#peersOf}, restricted to the run's loops; a peer outside the run joins nothing). A loop without
 * links is its own component. The component id is its smallest loop id (deterministic). Only the routing depends on this -
 * no result does.
 */
final class RecalcGrouping {
    private RecalcGrouping() {
    }

    /** loop id -> component id, for every loop of the plan. */
    static Map<String, String> components(RecalcPlan plan, CplmDynamicsParameterSetSupport.Lookup lookup) {
        Map<String, String> parent = new TreeMap<>();
        for (String loop : plan.loopIds()) parent.put(loop, loop);
        for (String loop : plan.loopIds()) {
            List<String> peers = CplmPeerFanoutSupport.peersOf(loop, lookup);
            for (String peer : peers) if (parent.containsKey(peer)) union(parent, loop, peer);
        }
        Map<String, String> out = new HashMap<>();
        for (String loop : parent.keySet()) out.put(loop, find(parent, loop));
        return out;
    }

    private static String find(Map<String, String> parent, String x) {
        String root = x;
        while (!parent.get(root).equals(root)) root = parent.get(root);
        return root;
    }

    /** The smaller id stays the root, so a component's id is its smallest member. */
    private static void union(Map<String, String> parent, String a, String b) {
        String ra = find(parent, a), rb = find(parent, b);
        if (ra.equals(rb)) return;
        if (ra.compareTo(rb) < 0) parent.put(rb, ra); else parent.put(ra, rb);
    }

    /** {@code keyBy}: a loop's component. */
    static final class Key implements KeySelector<String, String>, Serializable {
        private static final long serialVersionUID = 1L;
        private final HashMap<String, String> componentOf;

        Key(Map<String, String> componentOf) {
            this.componentOf = new HashMap<>(componentOf);
        }

        @Override
        public String getKey(String loopId) {
            String c = componentOf.get(loopId);
            return c == null ? loopId : c;
        }
    }
}
