package com.ams.flink.cplm.fusion;

import com.ams.flink.cplm.CplmLongDiagnosticsResult;
import com.ams.flink.cplm.CplmLoopDynamicsProfile;
import com.ams.flink.cplm.FusionStep;
import com.ams.flink.cplm.condition.ConditionEvent;
import com.ams.flink.cplm.condition.OpenConditions;
import com.ams.flink.cplm.health.HealthTimeline;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * CHG-410: in WATCH, the used PV's unusable / simulated time is excluded all the same ({@link HealthLanes#mandatory}).
 *
 * CHG-302 / CHG-304 (H2.3, H2.4): which health a window is fused with - one rule for the live fusion job and every
 * bounded path (recalculation, replay, on-demand, evidence rebuild):
 * <ul>
 *   <li>records written before H2 only: the old reading (newest per role), unchanged</li>
 *   <li>H2 records, switch ENFORCE at the window end: the lanes read across the window</li>
 *   <li>H2 records, switch WATCH (the default): NO health - the verdict is byte-identical to a loop with no device
 *       linked; the window reading is kept aside for the watch record</li>
 * </ul>
 */
public final class HealthFusion {

    private HealthFusion() {
    }

    /** The lanes a window is fused with ({@link #applied}) and, for a loop with a linked device, the window reading. */
    public static final class Choice {
        public final HealthLanes applied;
        /** The H2 window reading when a device is linked in the window (null otherwise). */
        public final HealthLanes watched;
        public final boolean enforced;

        Choice(HealthLanes applied, HealthLanes watched, boolean enforced) {
            this.applied = applied;
            this.watched = watched;
            this.enforced = enforced;
        }
    }

    public static Choice choose(HealthTimeline t, long windowStartMs, long windowEndMs) {
        if (t == null || !t.isH2()) return new Choice(HealthLanes.of(t == null ? new HashMap<>() : t.legacy()), null, false);
        HealthLanes w = HealthLanes.windowed(t, windowStartMs, windowEndMs);
        boolean enforce = t.enforcedAt(windowEndMs);
        if (enforce) return new Choice(w, w.configured() ? w : null, true);
        // CHG-410 (R02 12.3): watch-only validates NEW policy; it never suspends the exclusion of unusable (F / BAD) or
        // simulated (C) data on the PV the calculation uses - that part is applied in WATCH too
        HealthLanes mandatory = HealthLanes.mandatory(w);
        return new Choice(mandatory != null ? mandatory : HealthLanes.none(), w.configured() ? w : null, false);
    }

    /** The live step: the published outcome, and the HEALTH_EFFECT record when health changes (or would change) it. */
    public static final class Step {
        public final FusionStep.Outcome outcome;
        public final String effectRecord;

        Step(FusionStep.Outcome outcome, String effectRecord) {
            this.outcome = outcome;
            this.effectRecord = effectRecord;
        }
    }

    public static Step apply(CplmLongDiagnosticsResult longD, List<String> priorFamilies, Map<String, ConditionEvent> open,
                             HealthTimeline t, CplmLoopDynamicsProfile profile, ObjectMapper m, long nowMs) {
        Choice c = choose(t, longD.windowStartMs, longD.windowEndMs);
        String record = null;
        if (c.watched != null) {
            // the other reading first, on a copy of the long record (fusion marks the pair on it)
            CplmLongDiagnosticsResult copy = CplmLongDiagnosticsResult.fromJson(longD.toJson());
            if (copy != null) {
                copy.resolvedProfile = longD.resolvedProfile;
                FusionStep.Outcome other = FusionStep.apply(copy, priorFamilies, OpenConditions.of(new HashMap<>(open)),
                        c.enforced ? HealthLanes.none() : c.watched, profile);
                FusionStep.Outcome published = FusionStep.apply(longD, priorFamilies, OpenConditions.of(new HashMap<>(open)), c.applied, profile);
                record = c.enforced
                        ? HealthEffectRecord.json(m, longD, published.result(), other.result(), c.watched, true, nowMs)
                        : HealthEffectRecord.json(m, longD, other.result(), published.result(), c.watched, false, nowMs);
                return new Step(published, record);
            }
        }
        return new Step(FusionStep.apply(longD, priorFamilies, OpenConditions.of(new HashMap<>(open)), c.applied, profile), null);
    }
}
