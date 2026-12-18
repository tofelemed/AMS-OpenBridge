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

    PairHealthInput NONE = (loopId, start, end) -> Validity.UNKNOWN;
}
