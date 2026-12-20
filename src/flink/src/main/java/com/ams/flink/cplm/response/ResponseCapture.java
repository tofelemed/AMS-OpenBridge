package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.cascade.RoleInput;
import com.ams.flink.cplm.response.event.CaptureStateMachine;
import com.ams.flink.cplm.response.event.EventType;
import com.ams.flink.cplm.response.event.InputPathResolver;
import com.ams.flink.cplm.response.event.ResponseEvent;
import com.ams.flink.cplm.response.event.ResponseEventDetector;
import com.ams.flink.cplm.response.metrics.EventDataset;

import java.io.Serializable;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * Per-loop capture state for G12 (spec §2.4), serialisable so it lives in Flink keyed state. Keeps
 * a bounded ring of recent samples (pre-support + capture), detects reference and applied-input
 * events on the ring, drives the {@link CaptureStateMachine} with the segmentation triggers
 * (mode transfer, source gap, health ineligibility) and closes a capture when the output has been
 * stable for the tail dwell or the maximum duration guard fires. Every closed capture is handed
 * out as a {@link Closed} bundle; nothing is estimated here.
 */
public final class ResponseCapture implements Serializable {
    private static final long serialVersionUID = 1L;

    /** A capture that ended, with everything the evaluator needs. */
    public static final class Closed implements Serializable {
        private static final long serialVersionUID = 1L;
        public final ResponseEvent event;
        public final EventDataset data;
        public final double u0, r0, r1;
        public final Double duApplied;
        public final String pathReason;
        public final boolean uAppliedAvailable;
        /** CHG-212: the tuning in force at the step, {@code [sinceS, p, i, d]} (NaN = not sent); null when none had arrived. */
        public final double[] tuningAtT0;

        Closed(ResponseEvent event, EventDataset data, double u0, double r0, double r1, Double duApplied, String pathReason, boolean uAppliedAvailable) {
            this(event, data, u0, r0, r1, duApplied, pathReason, uAppliedAvailable, null);
        }

        Closed(ResponseEvent event, EventDataset data, double u0, double r0, double r1, Double duApplied, String pathReason, boolean uAppliedAvailable,
               double[] tuningAtT0) {
            this.event = event;
            this.data = data;
            this.u0 = u0;
            this.r0 = r0;
            this.r1 = r1;
            this.duApplied = duApplied;
            this.pathReason = pathReason;
            this.uAppliedAvailable = uAppliedAvailable;
            this.tuningAtT0 = tuningAtT0;
        }
    }

    private final ResponseJobConfig cfg;
    private final String loopId;
    private final String bundleHash;
    private final List<double[]> ring = new ArrayList<>();          // [tS, pv, sp, uApplied, valid(1/0), modeAuto(1/0)]
    private final CaptureStateMachine machine;
    private final double retainedS;
    private double lastTs = Double.NaN;
    /** Samples ignored at the boundary (checkpointed with the capture; the job mirrors them as Flink counters). */
    public long droppedDuplicate, droppedLate;
    private String lastMode = null;
    private String commandPath = "OP_TO_VALVE";
    private boolean healthIneligible;
    private boolean vpMappedAtCapture;
    private Boolean lastVpUsable;
    private double lastEventT0 = Double.NaN;
    /** A change of the open event's driving signal seen since (s) and its value - a second step supersedes after eventDwellS (NR-007). */
    private double changeSinceS = Double.NaN;
    private double changeValue = Double.NaN;
    private final EventGuards guards;
    private final java.util.Set<String> emitted = new java.util.HashSet<>();
    /** CHG-212: the loop's P / I / D as they changed (see TuningHistory). */
    private final TuningHistory tuning = new TuningHistory();

    /** The settings this capture runs under (a bundle pins a capture for its whole event; a new bundle takes effect between events). */
    public ResponseJobConfig config() {
        return cfg;
    }

    /** True while no event is being captured: a new bundle may take over here without cutting an event. */
    public boolean idle() {
        return machine.state() == CaptureStateMachine.State.IDLE
                || machine.state() == CaptureStateMachine.State.COMPLETE
                || machine.state() == CaptureStateMachine.State.REJECTED
                || machine.state() == CaptureStateMachine.State.CENSORED;
    }

    public ResponseCapture(String loopId, ResponseJobConfig cfg) {
        this.loopId = loopId;
        this.cfg = cfg;
        this.bundleHash = cfg.bundleHash();
        this.machine = new CaptureStateMachine(cfg.preSupportS, cfg.minCaptureS, cfg.maxCaptureS);
        this.guards = new EventGuards(cfg);
        this.retainedS = cfg.preSupportS + cfg.maxCaptureS + cfg.tailDwellS;
    }

    public CaptureStateMachine machine() { return machine; }

    /** CHG-212: a capture that replaces this loop's previous one (new bundle or ranges, between events) keeps its tuning history. */
    public void inheritTuning(ResponseCapture previous) {
        if (previous != null && previous != this) tuning.copyFrom(previous.tuning);
    }

    /** CHG-212: the open event (step at t0) is censored TUNING_CHANGED when P, I or D changed after its step. */
    private List<Closed> tuningFromStep(double t0) {
        double at = tuning.firstChangeAfter(t0);
        if (machine.open() == null || Double.isNaN(at)) return Collections.emptyList();
        machine.onTuningChanged(at);
        guards.reset();
        return closeLast();
    }

    /** CHG-290: the open event (if any) is censored CONTEXT_CHANGED and closed - its loop's cascade role changed under it. */
    public List<Closed> onContextChanged(double atS) {
        if (machine.open() == null) return Collections.emptyList();
        machine.onBindingOrConfigChange(atS);
        guards.reset();
        return closeLast();
    }

    public void setCommandPath(String commandPath) { this.commandPath = commandPath == null ? "UNKNOWN" : commandPath; }

    /**
     * CHG-308 (loop types H2, System Response hook): the instrument-health gate for the NEXT sample - set by
     * {@link ResponseHealthGate#beforeSample} only when health is enforced and the loop's PV transmitter or positioner is in
     * F or C over the open event (or the span a new one would use). The next {@link #onSample} then censors the open event
     * HEALTH_INELIGIBLE and opens none. False by default (no health linked, or WATCH): nothing changes.
     */
    public void setHealthIneligible(boolean ineligible) {
        this.healthIneligible = ineligible;
    }

    /** Called when the loop's PV instrument becomes INELIGIBLE / recovers (from the health context stream). */
    public List<Closed> onHealth(boolean ineligible, double atS) {
        this.healthIneligible = ineligible;
        if (ineligible && machine.open() != null) {
            machine.onHealthIneligible(atS);
            return closeLast();
        }
        return Collections.emptyList();
    }

    /**
     * One accepted sample; returns the captures closed by it (usually none). {@code vpUsable} says whether
     * VP is evidence for THIS sample (mapped, good, not held past vp_max_age_s): then VP is the applied
     * input, otherwise OP is (spec §2.3, §2.7).
     */
    public List<Closed> onSample(CplmNormalizedSample s, boolean vpUsable) {
        return onSample(s, vpUsable, null);
    }

    /**
     * CHG-290 (loop types Phase 3): one sample of a cascade member, entering the capture by its role ({@link RoleInput}: when
     * it counts for capture, the master's OP as the applied input, the slave's remote set-point steps, the master's
     * CASCADE_NOT_CLOSED censor, the command path). {@code role} null = the standalone rule, exactly as before.
     */
    public List<Closed> onSample(CplmNormalizedSample s, boolean vpUsable, RoleInput role) {
        double tS = s.eventTsMs / 1000.0;
        // owner decision 22 Nov 2026: capture only in the job's capture modes (default AUT); a cascade member by its role
        boolean auto = role == null ? cfg.capturesIn(s.mode) : role.capture;
        if (role != null && role.commandPath != null) commandPath = role.commandPath;
        boolean good = s.isGoodQuality() && Double.isFinite(s.pv) && Double.isFinite(s.sp) && Double.isFinite(s.op);
        boolean vpMapped = (role == null || !role.forceOp) && vpUsable && s.vp != null && Double.isFinite(s.vp);
        double uApplied = vpMapped ? s.vp : s.op;
        // CHG-399 (R02 18): a loop declaring what G12 does not support (voted / median / compensated PV, batch recipe, multi-stage
        // cascade) captures nothing - read from the sample, never kept in state; null for every other loop (unchanged)
        String unsupported = com.ams.flink.cplm.structure.SupportScope.g12Reason(s.loopStructure);
        List<Closed> closed = new ArrayList<>();
        // A re-delivered sample (same event time) or a late one (earlier time) is not a new observation on the
        // response grid and must never enter the ring - close() builds an EventDataset from the ring, where a
        // non-increasing time is an invariant violation. Lab 2026-09-25: that exception escaped processElement,
        // Flink restored the same ring from the checkpoint and threw again, for ever. Kafka into this job is
        // offset-checkpointed with the state and the producer is idempotent, so such a sample originates upstream
        // (an ingestion re-emit, both MQTT groups subscribed, a gateway with non-monotonic event times, a lab
        // simulator); it is counted, never silently absorbed - the job mirrors the counters to Prometheus.
        if (!Double.isNaN(lastTs) && tS <= lastTs) {
            if (tS == lastTs) droppedDuplicate++; else droppedLate++;
            return closed;
        }
        boolean timeGap = !Double.isNaN(lastTs) && tS - lastTs > cfg.maxGapS;
        // the applied input changing source (VP going stale, or a stale VP coming back) is a gap in the
        // applied-input support: samples on either side of it are not one series, so it is treated like one
        boolean inputSourceChange = lastVpUsable != null && lastVpUsable.booleanValue() != vpMapped;
        boolean gap = timeGap || inputSourceChange;

        // segmentation triggers on the open capture (the gap is judged BEFORE the new sample joins the ring)
        if (machine.open() != null) {
            if (gap) {
                machine.onSourceGap(lastTs);
                closed.addAll(closeLast());
            } else if (lastMode != null && auto != "AUT".equals(lastMode) && !auto) {
                if (role != null && role.selectorLeave) machine.onNotSelected(tS);              // CHG-365: an override candidate
                else if (role != null && role.cascadeLeave) machine.onCascadeNotClosed(tS); else machine.onModeTransfer(tS);
                closed.addAll(closeLast());
            } else if (healthIneligible) {                                         // CHG-308: never teaches a model
                machine.onHealthIneligible(tS);
                closed.addAll(closeLast());
            } else if (unsupported != null) {                                      // CHG-399: declared after the event opened
                machine.onNotSupported(unsupported, tS);
                closed.addAll(closeLast());
            }
        }
        // a gap longer than maxGapS is a break in support (spec §2.7): samples before it can neither be
        // pre-support for a new event nor be bridged into one, so the ring restarts after it
        if (gap) {
            ring.clear();
            lastEventT0 = Double.NaN;
        }
        ring.add(new double[] {tS, s.pv, s.sp, uApplied, good ? 1 : 0, auto ? 1 : 0});
        evict(tS);
        lastTs = tS;
        lastMode = auto ? "AUT" : "MAN";
        lastVpUsable = vpMapped;
        boolean tuningChanged = tuning.note(s.p, s.i, s.d, tS, retainedS);
        if (healthIneligible || unsupported != null) return closed;

        if (machine.open() == null) {
            if (auto && good) closed.addAll(detect(vpMapped, tS, role != null && role.remoteReference, role != null && role.referenceOnly));   // no authority, no capture (spec §2.4)
        } else {
            // NR-007 (lab finding: the streaming capture never looked for a second step while one was open, so an interrupted
            // step read COMPLETE): a sustained change of the open event's driving signal supersedes it - the first event is
            // CENSORED SUPERSEDED_BY_EVENT and emitted, the second carries the whole input sequence
            // CHG-212: a retune while the event is open makes it a response to two controllers
            if (tuningChanged && tS * 1000 > machine.open().t0Ms) {
                machine.onTuningChanged(tS);
                guards.reset();
                closed.addAll(closeLast());
                return closed;
            }
            // CHG-207: a valve sitting at its limit, or the PV outside its operating region, makes the event unmodellable
            String guard = guards.onSample(tS, uApplied, s.pv, good);
            if (guard != null) {
                closed.addAll(censorByGuard(guard, tS));
                return closed;
            }
            if (good && auto && supersedeOnChange(s.sp, uApplied, tS, vpMapped)) {
                closed.addAll(closeSuperseded());
                closed.addAll(tuningFromStep(lastEventT0));
                if (machine.open() == null) return closed;
                closed.addAll(guardFromStep(lastEventT0));                       // the merged event from its own step (lastEventT0, just set)
                if (machine.open() == null) return closed;
            }
            machine.onSample(tS);
            if (machine.state() == CaptureStateMachine.State.CENSORED) {
                guards.reset();
                closed.addAll(closeLast());
            } else if (settled(tS)) {
                guards.reset();
                machine.qualified(tS);
                if (machine.state() == CaptureStateMachine.State.QUALIFIED) {
                    machine.complete(tS);
                    closed.addAll(closeLast());
                } else {
                    closed.addAll(closeLast());
                }
            }
        }
        return closed;
    }

    /** True when a new step of the open event's driving signal has held for eventDwellS and the machine was handed the new event. */
    private boolean supersedeOnChange(double sp, double uApplied, double nowS, boolean vpMapped) {
        ResponseEvent open = machine.open();
        if (open == null || nowS - open.t0Ms / 1000.0 < cfg.eventDwellS) return false;
        boolean isReference = open.type != EventType.INPUT_TEST;
        double now = isReference ? sp : uApplied;
        if (Double.isNaN(now)) return false;
        // CHG-204: a reference event's signal is in PV units (the loop-scaled floor); an input test's is in % (unchanged)
        double threshold = isReference ? ResponseScale.of(cfg).refStepFloorEu() : CaptureDetectorSettings.inputStepFloorEu(cfg);
        // the signal's level after the LAST change of the open event (its post amplitude, or the newest carried change)
        double level = open.postAmplitude;
        if (!open.inputSequence.isEmpty()) level = open.inputSequence.get(open.inputSequence.size() - 1)[1];
        if (Math.abs(now - level) < threshold) { changeSinceS = Double.NaN; return false; }
        if (Double.isNaN(changeSinceS)) { changeSinceS = nowS; changeValue = now; return false; }
        if (Math.abs(now - changeValue) >= threshold) { changeSinceS = nowS; changeValue = now; return false; }   // still moving: not a step yet
        if (nowS - changeSinceS < cfg.eventDwellS) return false;
        double t0 = changeSinceS;
        EventType type = open.type;
        String pathId = InputPathResolver.resolve(commandPath, vpMapped, false).path.name();
        ResponseEvent next = new ResponseEvent(ResponseEvent.idFor(loopId, (long) (t0 * 1000), type, bundleHash), loopId, type, pathId,
                t0 * 1000, level, changeValue, Collections.singletonList(new double[] {t0 * 1000, changeValue}));
        next.preNoiseSigmaEu = open.preNoiseSigmaEu;                             // CHG-204: the noise before the chain's FIRST step
        lastEventT0 = t0;
        changeSinceS = Double.NaN;
        machine.onCandidate(next, nowS);                                          // censors the open one (SUPERSEDED_BY_EVENT) and opens the merged next
        return true;
    }

    /** CHG-440: {@code referenceOnly} (a cascade master) opens set-point events only - its OP moves are feedback, not tests. */
    private List<Closed> detect(boolean vpMapped, double nowS, boolean remoteReference, boolean referenceOnly) {
        int n = ring.size();
        if (n < 4) return Collections.emptyList();
        int from = 0;
        while (from < n - 1 && nowS - ring.get(from)[0] > cfg.preSupportS + cfg.eventDwellS) from++;
        int m = n - from;
        if (m < 4) return Collections.emptyList();
        double[] t = new double[m], sp = new double[m], u = new double[m];
        boolean[] valid = new boolean[m];
        for (int i = 0; i < m; i++) {
            double[] row = ring.get(from + i);
            t[i] = row[0];
            sp[i] = row[2];
            u[i] = row[3];
            valid[i] = row[4] > 0 && row[5] > 0;
        }
        ResponseEventDetector.Candidate ref = ResponseEventDetector.detect(t, sp, valid, CaptureDetectorSettings.reference(cfg));
        if (ref != null && alreadyCaptured(t[ref.index])) ref = null;
        ResponseEventDetector.Candidate inp = ref == null && !referenceOnly ? ResponseEventDetector.detect(t, u, valid, CaptureDetectorSettings.input(cfg)) : null;
        if (inp != null && alreadyCaptured(t[inp.index])) inp = null;
        ResponseEventDetector.Candidate c = ref != null ? ref : inp;
        if (c == null) return Collections.emptyList();
        boolean isReference = ref != null;
        double t0 = t[c.index];
        EventType type = isReference ? (c.type == EventType.RAMP_TRACKING ? EventType.RAMP_TRACKING
                : remoteReference ? EventType.CASCADE_SP_STEP : EventType.SERVO_STEP) : EventType.INPUT_TEST;   // CHG-290: a slave in CAS
        String pathId = InputPathResolver.resolve(commandPath, vpMapped, false).path.name();
        double pre = isReference ? sp[c.index - 1] : u[c.index - 1];
        double post = isReference ? sp[c.index] : u[c.index];
        ResponseEvent e = new ResponseEvent(ResponseEvent.idFor(loopId, (long) (t0 * 1000), type, bundleHash), loopId, type, pathId,
                t0 * 1000, pre, post, Collections.singletonList(new double[] {t0 * 1000, post}));
        e.preNoiseSigmaEu = preNoiseSigma(t0);                                   // CHG-204: measured once, here
        lastEventT0 = t0;
        vpMappedAtCapture = vpMapped;
        machine.onCandidate(e, t0);
        List<Closed> retuned = tuningFromStep(t0);                                // CHG-212: a retune between the step and now
        if (!retuned.isEmpty()) return retuned;
        List<Closed> censored = guardFromStep(t0);                                // the event opened eventDwellS after its step
        machine.onSample(nowS);                                                   // a no-op when the replay closed it
        return censored;
    }

    /**
     * Lab end-to-end run, 23 Nov: a step at or within the step dwell after the last event's step is that same move. An event
     * censored early (region exit, tuning change) closes while its step is still in the detection window; when the grid caught
     * the move part-way (OP 40 -> 42.5 -> 45), the detector found its second half one sample later and opened a second event.
     */
    private boolean alreadyCaptured(double candidateT0) {
        return !Double.isNaN(lastEventT0) && candidateT0 <= lastEventT0 + cfg.eventDwellS;
    }

    /**
     * CHG-207 final review I2: the guards see the open event from its step t0, not from the sample that opened it (eventDwellS
     * later): the ring from t0 is replayed through them; a guard met there censors and closes the event as a live sample would.
     */
    private List<Closed> guardFromStep(double t0) {
        if (machine.open() == null) return Collections.emptyList();
        EventGuards.Censor c = guards.replayFrom(ring, t0);
        return c == null ? Collections.<Closed>emptyList() : censorByGuard(c.reason, c.atS);
    }

    /** CHG-207: a guard met at tS censors the open event (ACTUATOR_CONSTRAINT or REGION_EXIT) and closes it. */
    private List<Closed> censorByGuard(String guard, double tS) {
        if ("ACTUATOR_CONSTRAINT".equals(guard)) machine.onActuatorConstraint(tS); else machine.onRegionExit(tS);
        guards.reset();
        return closeLast();
    }

    /**
     * The capture may close as settled only when the tail is BOTH a stable endpoint support (range within
     * stableBandEu over tailDwellS, spec §2.5 endpoints) AND inside the settle band around that endpoint for the
     * whole tail dwell - the same B_resp = max(abs, rel x |dy|, noise floor) the metric uses. Closing on the range
     * test alone left settle_response right-censored on captures the job itself had declared settled (lab, 2B).
     * CHG-204: both bands are in the loop's units and widen to its pre-step noise band (ResponseScale) from the
     * noise sigma stored on the event at detection; the metric (ResponseEvaluator) reads the same stored value for
     * its settle, baseline and endpoint bands, so the job's settle decision and settle_response use the same band.
     */
    private boolean settled(double nowS) {
        ResponseEvent e = machine.open();
        if (e == null) return false;
        double t0 = e.t0Ms / 1000.0;
        if (nowS - t0 < cfg.minCaptureS) return false;
        double from = nowS - cfg.tailDwellS;
        List<Double> tail = new ArrayList<>();
        for (int i = ring.size() - 1; i >= 0; i--) {
            double[] row = ring.get(i);
            if (row[0] < from) break;
            if (row[4] == 0) continue;
            tail.add(row[1]);
        }
        if (tail.size() < 3) return false;
        double min = Double.POSITIVE_INFINITY, max = Double.NEGATIVE_INFINITY;
        for (double v : tail) {
            min = Math.min(min, v);
            max = Math.max(max, v);
        }
        ResponseScale scale = ResponseScale.of(cfg);
        if (max - min > scale.stableBandEu(e.preNoiseSigmaEu)) return false;
        double yss = median(tail);
        List<Double> pre = new ArrayList<>();
        for (double[] row : ring) if (row[0] >= t0 - cfg.preSupportS && row[0] < t0 && row[4] > 0) pre.add(row[1]);
        double dy = pre.size() >= 3 ? yss - median(pre) : 0;
        double band = com.ams.flink.cplm.response.metrics.Settling.responseBand(scale.absSettlingBandEu(), cfg.relSettlingBand, dy, scale.noiseFloorEu(e.preNoiseSigmaEu));
        // the settle dwell is measured from the band ENTRY - the earliest sample from which every later sample is
        // in band - exactly as the metric measures it; "every sample inside the trailing window is in band" is
        // weaker when the window's start falls between samples (lab: entry 4.3 s inside the window -> censored)
        double entry = Double.NaN;
        for (int i = ring.size() - 1; i >= 0; i--) {
            double[] row = ring.get(i);
            if (row[0] < t0) break;
            if (row[4] == 0) continue;
            if (Math.abs(row[1] - yss) > band) break;
            entry = row[0];
        }
        return !Double.isNaN(entry) && nowS - entry >= cfg.tailDwellS;
    }

    /** CHG-204: the PV noise sigma before t0 on the samples the event dataset counts valid (good, AUTO), as the metric would read it. */
    private double preNoiseSigma(double t0) {
        List<double[]> rows = new ArrayList<>();
        for (double[] row : ring) if (row[0] >= t0 - cfg.preSupportS && row[0] < t0) rows.add(row);
        int m = rows.size();
        double[] t = new double[m], y = new double[m];
        boolean[] v = new boolean[m];
        for (int i = 0; i < m; i++) {
            double[] row = rows.get(i);
            t[i] = row[0];
            y[i] = row[1];
            v[i] = row[4] > 0 && row[5] > 0;
        }
        return ResponseScale.preStepNoiseSigma(t, y, v, t0, cfg.preSupportS);
    }

    private static double median(List<Double> vals) {
        List<Double> s = new ArrayList<>(vals);
        java.util.Collections.sort(s);
        int n = s.size();
        return n % 2 == 1 ? s.get(n / 2) : 0.5 * (s.get(n / 2 - 1) + s.get(n / 2));
    }

    private List<Closed> closeLast() {
        List<ResponseEvent> events = machine.events();
        if (events.isEmpty()) return Collections.emptyList();
        return close(events.get(events.size() - 1));
    }

    /** The event a supersede just censored: the one before the newly opened event. */
    private List<Closed> closeSuperseded() {
        List<ResponseEvent> events = machine.events();
        if (events.size() < 2) return Collections.emptyList();
        return close(events.get(events.size() - 2));
    }

    private List<Closed> close(ResponseEvent e) {
        if (Double.isNaN(e.tEndMs) || !emitted.add(e.eventId)) return Collections.emptyList();
        double t0 = e.t0Ms / 1000.0, tEnd = e.tEndMs / 1000.0, from = t0 - cfg.preSupportS;
        List<double[]> rows = new ArrayList<>();
        // strictly increasing by construction since the guard in onSample; a ring restored from a checkpoint taken
        // before it could still carry a duplicate, so the closer skips any row whose time does not advance (review I2)
        for (double[] row : ring) {
            if (row[0] < from || row[0] > tEnd) continue;
            if (!rows.isEmpty() && !(row[0] > rows.get(rows.size() - 1)[0])) continue;
            rows.add(row);
        }
        if (rows.size() < 4) return Collections.emptyList();
        int m = rows.size();
        double[] t = new double[m], y = new double[m], r = new double[m], u = new double[m];
        boolean[] v = new boolean[m];
        double u0 = Double.NaN, r0 = Double.NaN, r1 = Double.NaN;
        for (int i = 0; i < m; i++) {
            double[] row = rows.get(i);
            t[i] = row[0];
            y[i] = row[1];
            r[i] = row[2];
            u[i] = row[3];
            v[i] = row[4] > 0 && row[5] > 0;
            if (row[0] < t0 && v[i]) {
                u0 = row[3];
                r0 = row[2];
            }
            if (v[i]) r1 = row[2];
        }
        if (Double.isNaN(u0)) u0 = u[0];
        if (Double.isNaN(r0)) r0 = r[0];
        if (Double.isNaN(r1)) r1 = r[m - 1];
        InputPathResolver.Resolution res = InputPathResolver.resolve(commandPath, vpMappedAtCapture, false);
        Double du = e.type == EventType.INPUT_TEST ? e.postAmplitude - e.preAmplitude : null;
        EventDataset d = new EventDataset(t, y, r, u, v, t0, tEnd);
        return Collections.singletonList(new Closed(e, d, u0, r0, r1, du, res.reason, res.uAppliedAvailable, tuning.at(t0)));
    }

    private void evict(double nowS) {
        while (!ring.isEmpty() && nowS - ring.get(0)[0] > retainedS) ring.remove(0);
    }
}
