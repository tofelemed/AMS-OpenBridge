package com.ams.flink.cplm.structure;

import java.io.Serializable;

/**
 * CHG-269 hook for instrument health (Phase H2, built elsewhere): cause rule 1 asks whether each loop's measurement is
 * valid. Phase 2 reads only what the samples themselves say (PV quality, {@link RoleDefaults#INSTRUMENT_BAD_SHARE}); a
 * device state from the PRM feed answers here once H2 wires it into the Long job. {@link #NONE} (the Phase 2 value) knows
 * nothing and never overrides the sample quality - absence of health is never "healthy" and never a fault.
 */
public interface PairHealthInput extends Serializable {

    enum Validity { VALID, INVALID, UNKNOWN }

    /** The measurement validity of a loop's PV over the window [start, end). */
    Validity measurement(String loopId, long start, long end);

    /**
     * H2 (CHG-303): the validity of a loop's valve positioner over the window - a failed positioner makes "the valve
     * position does not follow" an instrument fact, not a valve finding. UNKNOWN unless the health lanes know.
     */
    default Validity positioner(String loopId, long start, long end) {
        return Validity.UNKNOWN;
    }

    /**
     * CHG-414 (R02 12.3, 12.4; H1, H10): the intervals of [start, end) in which the loop's PV measurement is not usable
     * (F / BAD, or C function check / simulation), each with the source's own diagnostic. A dependent calculation removes
     * exactly that time; the rest of the span stays usable (a slave's local tracking while its master's PV is invalid).
     * {@link HealthMask#unknown} (known = false) when health does not know the signal - never "healthy".
     */
    default com.ams.flink.cplm.health.HealthMask measurementMask(String loopId, long start, long end) {
        return com.ams.flink.cplm.health.HealthMask.unknown("PV", start, end);
    }

    /** CHG-414: the same for the loop's valve positioner(s) - the union over its valves (split range: one lane each). */
    default com.ams.flink.cplm.health.HealthMask positionerMask(String loopId, long start, long end) {
        return com.ams.flink.cplm.health.HealthMask.unknown("VP", start, end);
    }

    PairHealthInput NONE = (loopId, start, end) -> Validity.UNKNOWN;
}
