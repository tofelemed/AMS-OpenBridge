package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.structure.CompoundMode.Word;

import java.util.List;

/**
 * CHG-265 (loop types Phase 2, item 2.2): time in the loop's OWN normal mode. A cascade slave's normal mode is CAS, so
 * AUT on a slave is "not in normal mode" (the operator took the set point over), and a master's IMAN is never "manual".
 * Only for a loop whose registry declares a normal mode (cplm.loop.structure normalMode); a loop without one keeps
 * today's rule and publishes nothing new (the parity rule).
 *
 * <pre>
 * Declared   Counts as in normal mode
 * AUT        AUT, CAS, RCAS, SUP  (closed-loop control, as today's auto rule)
 * CAS        CAS, RCAS            (a cascade / remote cascade set point; CENTUM's "closed" for a slave)
 * RCAS       RCAS
 * MAN        MAN, ROUT            (a loop the plant runs by hand: judging stays excluded by G1, but it is not off-normal)
 * </pre>
 */
public final class NormalMode {

    private NormalMode() {
    }

    /** Whether {@code mode} is the declared normal mode; false for no mode, an unknown word or an unknown declaration. */
    public static boolean in(String normalMode, String mode) {
        if (normalMode == null) return false;
        Word w = CompoundMode.actual(mode);
        if (w == null) return false;
        switch (normalMode.trim().toUpperCase(java.util.Locale.ROOT)) {
            case "AUT": return w == Word.AUT || w == Word.CAS || w == Word.RCAS || w == Word.SUP;
            case "CAS": return w == Word.CAS || w == Word.RCAS;
            case "RCAS": return w == Word.RCAS;
            case "MAN": return w == Word.MAN || w == Word.ROUT;
            default: return false;
        }
    }

    /**
     * The share of the KNOWN-mode {@code samples} in the normal mode; null when no sample had a known mode (unavailable).
     * CHG-420 (R02 15.2, item M5): an unknown mode is not off-normal and no time is not 0 % - the unknown share and the
     * duty-based compliance are on {@link NormalModeDetail}.
     */
    public static Double share(List<CplmNormalizedSample> samples, String normalMode) {
        NormalModeDetail d = NormalModeDetail.of(samples, normalMode, null);
        return d == null ? null : d.knownPct;
    }

    /** The declared normal mode the newest (last) sample carries; null when it declares none. */
    public static String declared(List<CplmNormalizedSample> samples) {
        if (samples == null) return null;
        for (int i = samples.size() - 1; i >= 0; i--) {
            CplmNormalizedSample s = samples.get(i);
            if (s == null) continue;
            return s.loopStructure == null ? null : s.loopStructure.normalMode;
        }
        return null;
    }
}
