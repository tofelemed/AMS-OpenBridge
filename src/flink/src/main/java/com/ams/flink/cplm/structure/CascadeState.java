package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.structure.CompoundMode.Word;

/**
 * CHG-264 (loop types Phase 2, item 2.1): the state of a cascade at one instant, from both loops' modes. The SLAVE's
 * mode decides open or closed; the master's mode only says whether the master itself is controlling
 * (loop-types-centum-mode-logic.md section 3, owner decision 18 Dec 2026):
 *
 * <pre>
 * Slave mode       Master mode              State
 * CAS              AUT / CAS / RCAS (SUP)   CLOSED
 * CAS              MAN / ROUT               MASTER_MANUAL           (slave follows the operator's value)
 * CAS              IMAN / TRK / O/S / PRD   MASTER_NOT_CONTROLLING
 * CAS              no data / unknown        UNKNOWN                 (no pair claim)
 * RCAS             any                      SUPERVISORY_SP          (set point from a computer / APC: no closed-pair claim)
 * AUT              any                      OPEN                    (slave on its own set point)
 * MAN / ROUT       any                      OPEN_SLAVE_MANUAL       (one problem, the slave's)
 * PRD              any                      PRIMARY_DIRECT          (the master drives the valve)
 * IMAN / TRK / O/S any                      SLAVE_NOT_CONTROLLING
 * SUP / unknown    any                      UNKNOWN
 * </pre>
 *
 * Who is judged in each state (SME note table 2.1): {@link #masterJudged} / {@link #slaveJudged}. When a loop is not
 * judged, {@link #masterExclusion} / {@link #slaveExclusion} name why - null means the loop's own mode decides (its
 * MAN time is the ordinary G1 exclusion, as for any loop). UNKNOWN judges both loops on their own, never a pair claim.
 *
 * <p>R02 H5 (CHG-391, SME review R02 section 4.1, T02): a slave in RCAS takes its set point from a computer (APC), not
 * from the local master - CENTUM documents CAS (set point from the upstream block) and RCAS (set point from a computer)
 * apart. It is therefore {@link #SUPERVISORY_SP}: the slave is judged on its own control, the master's output does not
 * reach it (the master is not judged as a cascade master), and no closed-pair figure or cause is claimed. Declared last so
 * the earlier states keep their ordinals and their tie order.
 */
public enum CascadeState {
    CLOSED(true, true, null, null),
    MASTER_MANUAL(false, true, null, null),
    MASTER_NOT_CONTROLLING(false, true, Exclusion.NOT_CONTROLLING, null),
    OPEN(false, true, Exclusion.WAITING_FOR_SLAVE, null),
    OPEN_SLAVE_MANUAL(false, false, Exclusion.WAITING_FOR_SLAVE, null),
    PRIMARY_DIRECT(true, false, null, Exclusion.BYPASSED),
    SLAVE_NOT_CONTROLLING(false, false, Exclusion.WAITING_FOR_SLAVE, Exclusion.NOT_CONTROLLING),
    UNKNOWN(true, true, null, null),
    /** R02 H5: the slave in RCAS - set point from a computer, not the local master (no closed-pair claim). */
    SUPERVISORY_SP(false, true, Exclusion.WAITING_FOR_SLAVE, null);

    /** Why a loop is not judged; the verdict's diagnosis is {@code EXCLUDED_<name>}. */
    public enum Exclusion {
        /** A master whose slave is not in CAS: CENTUM holds it in IMAN; not a fault of the master. */
        WAITING_FOR_SLAVE,
        /** A slave in PRD: the master's output goes straight to the valve; the slave is bypassed. */
        BYPASSED,
        /** IMAN / TRK / O/S: the block is not controlling. */
        NOT_CONTROLLING
    }

    public final boolean masterJudged;
    public final boolean slaveJudged;
    public final Exclusion masterExclusion;
    public final Exclusion slaveExclusion;

    CascadeState(boolean masterJudged, boolean slaveJudged, Exclusion masterExclusion, Exclusion slaveExclusion) {
        this.masterJudged = masterJudged;
        this.slaveJudged = slaveJudged;
        this.masterExclusion = masterExclusion;
        this.slaveExclusion = slaveExclusion;
    }

    public boolean judged(boolean master) {
        return master ? masterJudged : slaveJudged;
    }

    public Exclusion exclusion(boolean master) {
        return master ? masterExclusion : slaveExclusion;
    }

    /** The state from the two mode values (compound modes resolved by {@link CompoundMode}); never null. */
    public static CascadeState of(String slaveMode, String masterMode) {
        return of(CompoundMode.actual(slaveMode), CompoundMode.actual(masterMode));
    }

    public static CascadeState of(Word slave, Word master) {
        if (slave == null) return UNKNOWN;
        switch (slave) {
            case RCAS: return SUPERVISORY_SP;                    // R02 H5: SP from a computer, not the local master
            case CAS:
                if (master == null) return UNKNOWN;
                switch (master) {
                    case AUT: case CAS: case RCAS: case SUP: return CLOSED;
                    case MAN: case ROUT: return MASTER_MANUAL;
                    default: return MASTER_NOT_CONTROLLING;       // IMAN, TRK, O/S, PRD
                }
            case AUT: return OPEN;
            case MAN:
            case ROUT: return OPEN_SLAVE_MANUAL;
            case PRD: return PRIMARY_DIRECT;
            case IMAN:
            case TRK:
            case OS: return SLAVE_NOT_CONTROLLING;
            default: return UNKNOWN;                              // SUP: not a CENTUM block mode
        }
    }

    /**
     * SME table 2.1 "AUT (not IMAN) / AUT or MAN: open, unexpected": the slave left CAS but the master does not report
     * IMAN. Standard CENTUM puts the master in IMAN by itself, so this points at the link, its scaling or the mode signal
     * (the gateway may send the master's set mode instead of the actual one). A note only, never a finding.
     */
    public static boolean unexpectedMasterMode(String slaveMode, String masterMode) {
        Word s = CompoundMode.actual(slaveMode);
        Word m = CompoundMode.actual(masterMode);
        boolean slaveOpen = s == Word.AUT || s == Word.MAN || s == Word.ROUT;
        boolean masterControlling = m == Word.AUT || m == Word.CAS || m == Word.RCAS;
        return slaveOpen && masterControlling;
    }
}
