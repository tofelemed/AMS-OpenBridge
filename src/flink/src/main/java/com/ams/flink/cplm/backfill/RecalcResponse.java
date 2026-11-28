package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.BoundedResponseReplay;
import com.ams.flink.cplm.response.G12Result;
import com.ams.flink.cplm.response.event.ResponseEvent;

import java.util.List;
import java.util.function.Consumer;

/**
 * CHG-235 (data-gap backfill, Task 4.2 Part A): the System Response events of a recalculation - what the live Response
 * job would have sent for the recalculated range had the samples been there in time:
 * <ul>
 *   <li><b>The replay:</b> the live job's per-loop step ({@link BoundedResponseReplay}: its capture, VP usability rule,
 *       evaluator, family, tuning and holdout) over the loop's samples in time order - its own warm-up read of
 *       [read-from - response warm-up, read-from) (ruling on concern 1: by default the live job's longest capture, 4 h),
 *       then the walk's own series of [read-from, last mark) (valid, each timestamp once) - each sample carrying the
 *       profile the live profile join gives it (registry + the segment's bundle, which names the events).</li>
 *   <li><b>Which events:</b> those that closed with their step (the event's t0) in [first mark - 24 h, last mark].
 *       Everything read before that is the warm-up: a capture already open at the range start is followed from its real
 *       step to its real close, keeps the id live gave it and is not sent again - nor does a part of it come back as a
 *       fresh event. An event still open at the last mark is not closed.</li>
 *   <li><b>The record:</b> the unchanged {@code G12Result.toJson()}, its purpose BACKFILL and analysis_run_id the run's
 *       (both top-level fields of the result), the event id the capture assigns ({@code ResponseEvent.idFor}: loop, step
 *       time, type, settings hash) - so a re-run gives the same ids, and the event a gap censored live keeps its id.</li>
 * </ul>
 */
public final class RecalcResponse {
    private RecalcResponse() {
    }

    /** Every closed event of the replay with its result, and whether it is sent (the test seam). */
    public interface Seen {
        void event(ResponseEvent event, G12Result result, boolean emitted);
    }

    /** Whether an event whose step lies at {@code t0Ms} is sent: inside [first mark - 24 h, last mark]. */
    public static boolean emits(RecalcPlan plan, double t0Ms) {
        return t0Ms >= plan.eventsFromMs() && t0Ms <= plan.lastMarkMs;
    }

    /**
     * Replays one loop; each sent event to {@code sink} as JSON. Returns how many were sent.
     *
     * @param warmup  the response warm-up's samples, before read-from (RecalcLoopFn.responsePrefix), in time order
     * @param samples the walk's samples of the loop (RecalcWalk.run), in time order, all at or after read-from
     * @param profile a fresh resolution of the loop's profile (the Response job resolves its own)
     */
    public static int replay(RecalcPlan plan, String loopId, List<CplmNormalizedSample> warmup, List<CplmNormalizedSample> samples,
                             CplmLoopDynamicsProfile profile, Consumer<String> sink, Seen seen) {
        BoundedResponseReplay replay = new BoundedResponseReplay(plan.responseConfig, CplmBackfillRecalcJob.PURPOSE, plan.analysisRunId);
        int sent = 0, closed = 0;
        for (List<CplmNormalizedSample> part : java.util.Arrays.asList(warmup, samples)) {
            for (CplmNormalizedSample s : part) {
                s.resolvedProfile = profile;                 // as the live profile join stamps each sample (the walk is done)
                for (BoundedResponseReplay.Event e : replay.onSample(s)) {
                    closed++;
                    boolean emitted = emits(plan, e.event.t0Ms);
                    if (emitted) {
                        sink.accept(e.result.toJson());
                        sent++;
                    }
                    seen.event(e.event, e.result, emitted);
                }
            }
        }
        if (replay.captureResets > 0 || replay.droppedSamples > 0) {
            System.out.println("CPLM_BACKFILL_RESPONSE_CAPTURE run=" + plan.analysisRunId + " loop=" + loopId + " closed=" + closed
                    + " sent=" + sent + " dropped_samples=" + replay.droppedSamples + " capture_resets=" + replay.captureResets);
        }
        return sent;
    }
}
