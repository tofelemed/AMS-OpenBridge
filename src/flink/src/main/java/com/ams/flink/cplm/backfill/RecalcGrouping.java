package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmPeerFanoutSupport;
import org.apache.flink.api.common.functions.Partitioner;
import org.apache.flink.api.java.functions.KeySelector;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;

/**
 * CHG-239 (Task 3.6): which loops of a run must share a subtask so {@link RecalcSeriesCache} can serve a peer read from the
 * loop that read it. The connected components of the run's loops over the registry's peer links
 * ({@link CplmPeerFanoutSupport#peersOf}, restricted to the run's loops; a peer outside the run joins nothing). A loop without
 * links is its own component. The component id is its smallest loop id (deterministic). Only the routing depends on this -
 * no result does. 3.6 review (Important 1): the components are numbered largest first (ties by the smaller id) and dealt
 * out by number modulo the subtasks ({@link ComponentNumber}, {@link Deal}) from a source that emits them in that order
 * ({@link #ordered}) - each component whole on one subtask, back to back, and the components spread evenly, where keyBy's
 * hash of the component id spread a batch of a few loops at random.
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

    /** The components' loops (each by loop id), largest component first, ties by the smaller component id. */
    private static List<List<String>> ranked(Map<String, String> componentOf) {
        Map<String, List<String>> members = new TreeMap<>();
        for (String loop : new TreeMap<>(componentOf).keySet()) {
            members.computeIfAbsent(componentOf.get(loop), c -> new ArrayList<>()).add(loop);
        }
        List<Map.Entry<String, List<String>>> byRank = new ArrayList<>(members.entrySet());
        byRank.sort((x, y) -> x.getValue().size() != y.getValue().size()
                ? Integer.compare(y.getValue().size(), x.getValue().size()) : x.getKey().compareTo(y.getKey()));
        List<List<String>> out = new ArrayList<>();
        for (Map.Entry<String, List<String>> e : byRank) out.add(e.getValue());
        return out;
    }

    /** The run's loops in the order the source emits them: component by component, in number order. */
    static List<String> ordered(Map<String, String> componentOf) {
        List<String> out = new ArrayList<>();
        for (List<String> component : ranked(componentOf)) out.addAll(component);
        return out;
    }

    /** loop id -> its component's number (0 = the largest component). */
    static Map<String, Integer> numbers(Map<String, String> componentOf) {
        Map<String, Integer> out = new HashMap<>();
        List<List<String>> ranked = ranked(componentOf);
        for (int i = 0; i < ranked.size(); i++) for (String loop : ranked.get(i)) out.put(loop, i);
        return out;
    }

    /** {@code partitionCustom}'s key: a loop's component number. */
    static final class ComponentNumber implements KeySelector<String, Integer>, Serializable {
        private static final long serialVersionUID = 1L;
        private final HashMap<String, Integer> numberOf;

        ComponentNumber(Map<String, Integer> numberOf) {
            this.numberOf = new HashMap<>(numberOf);
        }

        @Override
        public Integer getKey(String loopId) {
            Integer n = numberOf.get(loopId);
            if (n == null) throw new IllegalStateException("loop " + loopId + " has no component number (not in --loops-b64)");
            return n;
        }
    }

    /** {@code partitionCustom}: component number modulo the subtasks - the components dealt out in turn. */
    static final class Deal implements Partitioner<Integer> {
        private static final long serialVersionUID = 1L;

        @Override
        public int partition(Integer number, int partitions) {
            return Math.floorMod(number, partitions);
        }
    }
}
