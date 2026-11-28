package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.condition.ConditionEvent;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

/**
 * CHG-235 (data-gap backfill, Task 4.3 Part A): the condition events of a recalculation, from the walk's own replay of
 * the live {@code ConditionDetector} ({@link RecalcWalk}: the live Condition job's profile, every sample of the read in
 * time order) - what the live Condition job would have sent had the samples been there in time:
 * <ul>
 *   <li><b>Which:</b> CLOSED records only (cplm-api stores a condition from its CLOSED record, which carries all of it),
 *       ending in the recalculated range [first mark - 24 h, last mark] (the Part B contract: a condition that began in
 *       the warm-up and ended in the range is the live condition, same start, and may repair a gap-closed row). Never one
 *       still open at the last mark (nothing is closed that the detector did not close), and never one that started at
 *       the loop's first replayed sample: the read cut it, its true start is earlier.</li>
 *   <li><b>The record:</b> the unchanged {@code ConditionEvent.toJson()} plus top-level {@code purpose = BACKFILL} and the
 *       run's {@code analysis_run_id}. Its identity is (loop_id, gate, kind, start_ms) exactly as the detector computes it,
 *       so a re-run gives the same identities and a condition a gap cut live keeps its start.</li>
 * </ul>
 */
public final class RecalcConditions {
    private static final ObjectMapper MAPPER = new ObjectMapper();

    private RecalcConditions() {
    }

    /** Whether the replay's event {@code e} is sent; {@code firstSampleMs}: the loop's first replayed sample. */
    public static boolean emits(RecalcPlan plan, ConditionEvent e, long firstSampleMs) {
        return "CLOSED".equals(e.state) && e.startMs != firstSampleMs
                && e.endMs >= plan.eventsFromMs() && e.endMs <= plan.lastMarkMs;
    }

    /** The condition-topic record of a recalculated condition: the live JSON plus purpose BACKFILL and the run id. */
    public static String json(ConditionEvent e, String analysisRunId) {
        try {
            ObjectNode root = (ObjectNode) MAPPER.readTree(e.toJson());
            root.put("purpose", CplmBackfillRecalcJob.PURPOSE);
            root.put("analysis_run_id", analysisRunId);
            return MAPPER.writeValueAsString(root);
        } catch (java.io.IOException x) {
            throw new IllegalStateException("condition record of " + e.loopId + " did not re-parse: " + x.getMessage(), x);
        }
    }
}
