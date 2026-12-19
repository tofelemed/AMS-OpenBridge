package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.BoundedResponseReplay;
import com.ams.flink.cplm.response.G12Result;
import com.ams.flink.cplm.response.ResponseCapture;
import com.ams.flink.cplm.response.ResponseEvaluator;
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
 *   <li><b>CHG-239 (Task 3.7, option A) - only around the gap:</b> with the run's loaded range ({@link RecalcPlan#gapGiven})
 *       only the events whose step lies in W = [gap from - response warm-up, gap to + response warm-up] inside the range
 *       are sent, and only those are evaluated (the G12 fit) - plus the first event after W that leaves a holdout
 *       ({@link Selection}: its model check's reference may now be an event of the gap). The capture still runs over every
 *       sample above, as without the gap (variant b): an event's model check uses the loop's previous usable event, which
 *       may lie before W, and the capture's own state (an open event, the tuning in force and since when) reaches back to
 *       the stream's start - so every event of W is the full replay's, record for record. The events outside W are captured, not evaluated; each
 *       still leaves its holdout ({@code ResponseEvaluator.holdoutCandidate}). Without the gap every closed event is
 *       evaluated, as before.</li>
 * </ul>
 */
public final class RecalcResponse {
    private RecalcResponse() {
    }

    /** Every closed event of the replay with its result (null when it was not evaluated), and whether it is sent (the test seam). */
    public interface Seen {
        void event(ResponseEvent event, G12Result result, boolean emitted);
    }

    /** What one loop's replay did (the per-loop log line): events closed, evaluated (G12 fits run) and sent. */
    public static final class Counts {
        public final int closed, evaluated, sent;

        Counts(int closed, int evaluated, int sent) {
            this.closed = closed;
            this.evaluated = evaluated;
            this.sent = sent;
        }
    }

    /**
     * Whether an event whose step lies at {@code t0Ms} is sent: inside [first mark - 24 h, last mark]; CHG-239 (3.7) with the
     * run's gap, inside W ({@link RecalcPlan#responseEventsFromMs}, {@link RecalcPlan#responseEventsToMs}) - and, after W, the
     * one event {@link Selection} adds.
     */
    public static boolean emits(RecalcPlan plan, double t0Ms) {
        return t0Ms >= plan.responseEventsFromMs() && t0Ms <= plan.responseEventsToMs();
    }

    /**
     * CHG-239 (3.7, ruling on concern b): with the run's gap, the closed events evaluated and sent - every event of W, then
     * after W (t0 past gap to + warm-up) the first event that leaves a holdout, with any uncensored event closing before it.
     * Their model check (subgate E) reads the loop's previous usable event, which may now be an event of the gap; the chain
     * stops there because the holdout an event leaves depends on its capture alone (ResponseEvaluator.holdoutCandidate), and
     * that event's capture lies after the gap - so every later event sees what live saw. A censored event never reads the
     * holdout (ResponseEvaluator.censored). One holdout per loop, whatever the input path (the live job keys it by loop).
     * Sees each closed event once, in closing order.
     */
    static final class Selection implements java.util.function.Predicate<ResponseCapture.Closed> {
        private final RecalcPlan plan;
        private boolean chainOpen = true;

        Selection(RecalcPlan plan) {
            this.plan = plan;
        }

        @Override
        public boolean test(ResponseCapture.Closed c) {
            double t0 = c.event.t0Ms;
            if (t0 <= plan.gapToMs + plan.responseWarmupMs) return emits(plan, t0);
            if (!chainOpen || ResponseEvaluator.censored(c)) return false;
            if (ResponseEvaluator.holdoutCandidate(c) != null) chainOpen = false;
            return t0 >= plan.eventsFromMs() && t0 <= plan.lastMarkMs;
        }
    }

    /**
     * Replays one loop; each sent event to {@code sink} as JSON. Returns how many closed, were evaluated and were sent.
     *
     * @param warmup  the response warm-up's samples, before read-from (RecalcLoopFn.responsePrefix), in time order
     * @param samples the walk's samples of the loop (RecalcWalk.run), in time order, all at or after read-from
     * @param profile a fresh resolution of the loop's profile (the Response job resolves its own)
     */
    public static Counts replay(RecalcPlan plan, String loopId, List<CplmNormalizedSample> warmup, List<CplmNormalizedSample> samples,
                                CplmLoopDynamicsProfile profile, Consumer<String> sink, Seen seen) {
        return replay(plan, loopId, warmup, samples, java.util.Collections.<CplmNormalizedSample>emptyList(), profile, null, sink, seen);
    }

    /**
     * CHG-346 (loop types Phase 4, item 4.3): the same with the cascade partner's samples (time order; only those the live
     * partner fan-out would have copied to this loop) - each delivered before the own samples at or after its time, so a
     * master captures its outer events and a slave's events carry the partner's mode, as live. None = exactly as before.
     */
    public static Counts replay(RecalcPlan plan, String loopId, List<CplmNormalizedSample> warmup, List<CplmNormalizedSample> samples,
                                List<CplmNormalizedSample> partner, CplmLoopDynamicsProfile profile, Consumer<String> sink, Seen seen) {
        return replay(plan, loopId, warmup, samples, partner, profile, null, sink, seen);
    }

    /** CHG-309: as above with the loop's instrument health ({@code health} null = none), read as the live Response job reads it. */
    public static Counts replay(RecalcPlan plan, String loopId, List<CplmNormalizedSample> warmup, List<CplmNormalizedSample> samples,
                                CplmLoopDynamicsProfile profile, com.ams.flink.cplm.health.HealthTimeline health,
                                Consumer<String> sink, Seen seen) {
        return replay(plan, loopId, warmup, samples, java.util.Collections.<CplmNormalizedSample>emptyList(), profile, health, sink, seen);
    }

    /** CHG-346 + CHG-309: the partner's samples (Phase 4) and the loop's instrument health (H2) together - the full replay. */
    public static Counts replay(RecalcPlan plan, String loopId, List<CplmNormalizedSample> warmup, List<CplmNormalizedSample> samples,
                                List<CplmNormalizedSample> partner, CplmLoopDynamicsProfile profile,
                                com.ams.flink.cplm.health.HealthTimeline health, Consumer<String> sink, Seen seen) {
        int p = 0;
        BoundedResponseReplay replay = new BoundedResponseReplay(plan.responseConfig, CplmBackfillRecalcJob.PURPOSE, plan.analysisRunId)
                .withHealth(health);
        if (plan.gapGiven) replay.evaluateOnly(new Selection(plan));         // an event it leaves out is captured, never fitted
        int sent = 0, closed = 0;
        for (List<CplmNormalizedSample> part : java.util.Arrays.asList(warmup, samples)) {
            for (CplmNormalizedSample s : part) {
                s.resolvedProfile = profile;                 // as the live profile join stamps each sample (the walk is done)
                while (p < partner.size() && partner.get(p).eventTsMs <= s.eventTsMs) replay.onPartner(partner.get(p++));   // CHG-346
                for (BoundedResponseReplay.Event e : replay.onSample(s)) {
                    closed++;
                    boolean emitted = plan.gapGiven ? e.result != null : emits(plan, e.event.t0Ms);   // with the gap: sent = evaluated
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
                    + " evaluated=" + replay.evaluated + " sent=" + sent + " dropped_samples=" + replay.droppedSamples
                    + " capture_resets=" + replay.captureResets);
        }
        return new Counts(closed, (int) replay.evaluated, sent);
    }
}
