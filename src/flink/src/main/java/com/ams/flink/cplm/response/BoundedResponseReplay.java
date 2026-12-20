package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.controller.CentumTuning;
import com.ams.flink.cplm.response.cascade.TypeHoldout;
import com.ams.flink.cplm.response.cascade.TypeResponseContext;
import com.ams.flink.cplm.response.cascade.TypeResponseStep;
import com.ams.flink.cplm.response.controller.ControllerSnapshot;
import com.ams.flink.cplm.response.event.ResponseEvent;
import com.ams.flink.cplm.response.metrics.EventDataset;
import com.ams.flink.cplm.response.model.ModelFamily;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.function.Predicate;

/**
 * CHG-235 (data-gap backfill, Task 4.2 Part A): the live Response job's per-loop step outside a keyed operator, for the
 * bounded recalculation's replay of one loop's samples in time order. It is {@code ResponseProcessFunction.processElement}
 * with the keyed state held as fields, and it calls the live function's own code for every decision:
 * <ul>
 *   <li>the capture: {@code captureFor} (a bundle or range change takes over between events, never inside one) and
 *       {@link ResponseCapture#onSample} with the live VP usability rule ({@code s.vpEligible(cfg.vpMaxAgeS)});</li>
 *   <li>a closed capture: the evaluator per settings ({@code evaluatorFor}), the family ({@code familyFor}), the tuning
 *       at the step, the loop's holdout (the previous usable event), {@code withTuning} - as live;</li>
 *   <li>a poisoned capture state (IllegalArgument / IllegalState from the capture) drops this loop's capture, as live.</li>
 * </ul>
 * One difference, by design: a result's emitted_at_ms is the closing sample's event time - the instant the live operator
 * would have evaluated it had the sample arrived on time (live: its processing time) - so a re-run gives the same result.
 * The evidence artifacts the live job also emits are not kept here.
 * CHG-239 (Task 3.7): {@link #evaluateOnly} limits the evaluation (the G12 fit) to the closed events that pass a test; any
 * other closes with its result null and still leaves its holdout ({@link ResponseEvaluator#holdoutCandidate}: the capture
 * alone decides it), so every evaluated event sees the holdout the full replay gives it. The capture runs on every sample.
 */
public final class BoundedResponseReplay {
    private static final org.slf4j.Logger LOG = org.slf4j.LoggerFactory.getLogger(BoundedResponseReplay.class);
    private static final ObjectMapper MAPPER = new ObjectMapper();

    /** One closed capture and its result, evaluated as live evaluates it; the result is null when it was not evaluated. */
    public static final class Event {
        public final ResponseEvent event;
        public final G12Result result;

        Event(ResponseEvent event, G12Result result) {
            this.event = event;
            this.result = result;
        }
    }

    private final CplmResponseAnalysisJob.ResponseProcessFunction live;
    private final String purpose;
    private final String analysisRunId;
    private ResponseCapture capture;
    private EventDataset holdout;
    private Double holdoutU0;
    /**
     * CHG-296 (loop types Phase 3): a cascade member's role context, as live keeps it. The replay has no partner samples
     * (Phase 4.3 brings them), so the cascade state is UNKNOWN: a master captures no outer event here, a slave's inner events
     * are the live ones with the partner's mode unknown on their stamp.
     */
    private com.ams.flink.cplm.response.cascade.CascadeResponseContext cascadeContext;
    /**
     * CHG-346 (loop types Phase 4, item 4.3): the partner's recent samples, as live keeps them from the partner fan-out;
     * null until {@link #onPartner} is called (then a master's outer events and a slave's partner modes come back as live).
     */
    private com.ams.flink.cplm.response.cascade.PartnerTrack partnerTrack;
    /** CHG-365 (loop types Phase 5): a ratio / split range / override / feedforward loop's context and side holdouts, as live. */
    private TypeResponseContext typeContext;
    private final Map<String, TypeHoldout> sideHoldout = new HashMap<>();
    /** Samples the capture ignored (a duplicate or late time) and captures reset after a poisoned state - live counts these too. */
    public long droppedSamples, captureResets;
    /** CHG-239 (3.7): closed events evaluated (G12 fits run). */
    public long evaluated;
    private Predicate<ResponseCapture.Closed> evaluateIf = closed -> true;
    /** CHG-309: the loop's instrument health over the replayed period (H2 lanes); null = none, the replay runs as before. */
    private com.ams.flink.cplm.health.HealthTimeline health;

    /** {@code cfg}: the live Response job's settings (its --g12-* arguments); purpose and run id go on every result. */
    public BoundedResponseReplay(ResponseJobConfig cfg, String purpose, String analysisRunId) {
        this.live = new CplmResponseAnalysisJob.ResponseProcessFunction(cfg, purpose, analysisRunId);
        this.purpose = purpose;
        this.analysisRunId = analysisRunId;
    }

    /**
     * CHG-239 (3.7): evaluate only the closed events that pass {@code test}; default every one. The test sees each closed
     * event once, in closing order (the order the holdout follows), so it may keep state.
     */
    public BoundedResponseReplay evaluateOnly(Predicate<ResponseCapture.Closed> test) {
        this.evaluateIf = test;
        return this;
    }

    /**
     * CHG-346: one sample of the cascade partner, delivered before the own samples at or after its time (the live operator
     * adds every partner copy to its track; CHG-447: a late one showing the cascade not closed censors the master's open event).
     */
    public void onPartner(CplmNormalizedSample partner) {
        if (partnerTrack == null) partnerTrack = new com.ams.flink.cplm.response.cascade.PartnerTrack();
        partnerTrack.add(partner);
        com.ams.flink.cplm.response.cascade.CascadeResponseStep.onPartnerSample(partner, cascadeContext);   // CHG-447: as live
    }

    /**
     * CHG-309 (H2 design section 9): the loop's health timeline, read through {@link ResponseHealthGate} exactly as the live job
     * reads its health context - ENFORCE censors an event taken on a failed / function-checked PV transmitter or positioner,
     * WATCH only notes it.
     */
    public BoundedResponseReplay withHealth(com.ams.flink.cplm.health.HealthTimeline health) {
        this.health = health;
        return this;
    }

    /** One sample, its {@code resolvedProfile} set as the live profile join sets it; the events it closed (usually none). */
    public List<Event> onSample(CplmNormalizedSample s) {
        ResponseCapture c = live.captureFor(s, capture);
        ResponseJobConfig cfg = c.config();
        boolean vpUsable = s.vpEligible(cfg.vpMaxAgeS);
        long dropped0 = c.droppedDuplicate + c.droppedLate;
        ResponseHealthGate.beforeSample(c, health, s.eventTsMs / 1000.0);          // CHG-309: as live
        List<com.ams.flink.cplm.response.cascade.CascadeResponseStep.Stamped> closedNow;
        boolean member = com.ams.flink.cplm.response.cascade.CascadeResponseStep.applies(s, cascadeContext);
        boolean typed = !member && TypeResponseStep.applies(s, typeContext);   // CHG-365: own signals only - decides as live
        try {
            if (typed) {
                if (typeContext == null) typeContext = new TypeResponseContext();
                closedNow = TypeResponseStep.onSample(c, s, vpUsable, typeContext, cfg);
                if (typeContext.signature == null) {
                    typeContext = null;
                    sideHoldout.clear();
                }
            } else if (!member) {
                closedNow = com.ams.flink.cplm.response.cascade.CascadeResponseStep.unstamped(c.onSample(s, vpUsable));
            } else {
                if (cascadeContext == null) cascadeContext = new com.ams.flink.cplm.response.cascade.CascadeResponseContext();
                closedNow = com.ams.flink.cplm.response.cascade.CascadeResponseStep.onSample(c, s, vpUsable, partnerTrack, cascadeContext, cfg);
                if (cascadeContext.signature == null) cascadeContext = null;
            }
        } catch (IllegalArgumentException | IllegalStateException poisoned) {
            LOG.warn("bounded response capture reset for {} after {}: {}", s.loopId, poisoned.getClass().getSimpleName(), poisoned.getMessage());
            captureResets++;
            capture = null;
            return Collections.emptyList();
        }
        droppedSamples += c.droppedDuplicate + c.droppedLate - dropped0;
        List<Event> out = closedNow.isEmpty() ? Collections.<Event>emptyList() : new ArrayList<>(closedNow.size());
        ResponseEvaluator evaluator = closedNow.isEmpty() ? null : live.evaluatorFor(cfg);
        for (com.ams.flink.cplm.response.cascade.CascadeResponseStep.Stamped stamped : closedNow) {
            ResponseCapture.Closed closed = stamped.closed;
            String hk = stamped.holdoutKey;                                       // CHG-365: a split-range side's own holdout
            if (!evaluateIf.test(closed)) {
                EventDataset next = ResponseEvaluator.holdoutCandidate(closed);   // what evaluate() would have held, without the fit
                if (next != null && hk != null) {
                    sideHoldout.put(hk, TypeHoldout.of(next, closed.u0));
                } else if (next != null) {
                    holdout = next;
                    holdoutU0 = closed.u0;
                }
                out.add(new Event(closed.event, null));
                continue;
            }
            evaluated++;
            ModelFamily family = CplmResponseAnalysisJob.ResponseProcessFunction.familyFor(s);
            CentumTuning tuning = CentumTuning.of(closed.tuningAtT0, cfg);
            ControllerSnapshot controller = tuning == null ? ControllerSnapshot.unknown() : tuning.snapshot;
            TypeHoldout side = hk == null ? null : sideHoldout.get(hk);
            EventDataset prior = hk == null ? holdout : TypeHoldout.dataset(side);
            Double priorU0 = hk == null ? holdoutU0 : TypeHoldout.u0(side);
            ResponseEvaluator.Outcome o = evaluator.evaluate(closed, family, prior, priorU0 == null ? 0 : priorU0,
                    controller, s.eventTsMs, purpose, analysisRunId, 0);
            CplmResponseAnalysisJob.withTuning(o.result, tuning, MAPPER);
            ResponseHealthGate.onResult(o.result, closed, health, cfg.preSupportS);   // CHG-309: as live
            if (stamped.cascade != null) o.result.cascade = stamped.cascade;   // CHG-296: stamped as live
            if (stamped.structure != null) o.result.structure = stamped.structure;   // CHG-365
            out.add(new Event(closed.event, o.result));
            if (o.holdoutCandidate != null && hk != null) {
                sideHoldout.put(hk, TypeHoldout.of(o.holdoutCandidate, o.holdoutU0));
            } else if (o.holdoutCandidate != null) {
                holdout = o.holdoutCandidate;
                holdoutU0 = o.holdoutU0;
            }
        }
        capture = c;
        return out;
    }
}
