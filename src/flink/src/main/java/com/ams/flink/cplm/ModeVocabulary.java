package com.ams.flink.cplm;

import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.Locale;
import java.util.Map;
import java.util.Set;

/**
 * CHG-260 (loop types Phase 1, design section 4): the engine's copy of the one mode vocabulary,
 * {@code contracts/mode-vocabulary/v1.json} - every controller-mode word and its class.
 * ModeVocabularyContractTest reads that file and fails when this copy drifts from it.
 *
 * Other copies: ingestion-service Pipeline/ModeVocabulary.cs, frontend utils/modeVocabulary.ts.
 *
 * The automatic answer is the one {@link CplmNormalizedSample#isAutoMode()} always gave (P1-7): exact
 * words first (so IMAN / ROUT never reach the looser fallback), then a value containing AUTO or
 * CASCADE counts as automatic (compound vendor strings such as "AUTO-CAS"). v1 adds RCAS (automatic;
 * unrecognised before) and TRK, PRD, O/S, OOS (not automatic, as they already counted).
 */
public final class ModeVocabulary {

    /** A mode word's class; {@link #automatic} is what the KPIs and the short features count as closed-loop control. */
    public enum ModeClass {
        AUTOMATIC(true), CASCADE(true), REMOTE_CASCADE(true), SUPERVISORY(true),
        MANUAL(false), INITIALIZATION_MANUAL(false), TRACKING(false), PRIMARY_DIRECT(false), OUT_OF_SERVICE(false);

        public final boolean automatic;

        ModeClass(boolean automatic) {
            this.automatic = automatic;
        }
    }

    private static final Map<String, ModeClass> WORDS;

    static {
        Map<String, ModeClass> w = new LinkedHashMap<>();
        for (String s : new String[]{"AUTO", "AUT", "A", "AUTOMATIC", "NORMAL", "NORM"}) w.put(s, ModeClass.AUTOMATIC);
        for (String s : new String[]{"CAS", "CASC", "CASCADE", "RSP"}) w.put(s, ModeClass.CASCADE);
        w.put("RCAS", ModeClass.REMOTE_CASCADE);
        for (String s : new String[]{"DDC", "SUP", "SUPERVISORY"}) w.put(s, ModeClass.SUPERVISORY);
        for (String s : new String[]{"MAN", "MANUAL", "M", "LO", "LOCAL", "OFF", "ROUT"}) w.put(s, ModeClass.MANUAL);
        w.put("IMAN", ModeClass.INITIALIZATION_MANUAL);
        for (String s : new String[]{"TRK", "TRACK"}) w.put(s, ModeClass.TRACKING);
        w.put("PRD", ModeClass.PRIMARY_DIRECT);
        for (String s : new String[]{"O/S", "OOS"}) w.put(s, ModeClass.OUT_OF_SERVICE);
        WORDS = Collections.unmodifiableMap(w);
    }

    private ModeVocabulary() {
    }

    /** Every word with its class (the contract's {@code words}). */
    public static Map<String, ModeClass> words() {
        return WORDS;
    }

    /** The words that never count as automatic (manual, initialization-manual, tracking, primary-direct, out of service). */
    public static Set<String> notAutomaticWords() {
        Set<String> out = new LinkedHashSet<>();
        for (Map.Entry<String, ModeClass> e : WORDS.entrySet()) if (!e.getValue().automatic) out.add(e.getKey());
        return Collections.unmodifiableSet(out);
    }

    /**
     * The class of a DCS mode value: an exact word, else the AUTO / CASCADE fallback; null when blank, UNKNOWN or not
     * recognised. Never throws.
     */
    public static ModeClass classify(String mode) {
        if (mode == null) return null;
        String m = mode.trim().toUpperCase(Locale.ROOT);
        if (m.isEmpty() || "UNKNOWN".equals(m)) return null;
        ModeClass exact = WORDS.get(m);
        if (exact != null) return exact;
        // Compound vendor strings, e.g. "AUTO-CAS" (the P1-7 fallback, unchanged).
        if (m.contains("AUTO")) return ModeClass.AUTOMATIC;
        if (m.contains("CASCADE")) return ModeClass.CASCADE;
        return null;
    }

    /**
     * R02 H5 (CHG-391, SME review R02 section 4, T03): the class of an EXACT vocabulary word only - no "contains AUTO /
     * CASCADE" fallback. Used for loops in a control structure ({@code structure.CompoundMode}): an unmapped vendor string
     * is UNKNOWN there, never guessed from a substring. Null when blank, UNKNOWN or not a word. The standalone answer
     * ({@link #classify} / {@link #isAutomatic}) keeps its fallback (the contract and the parity rule).
     */
    public static ModeClass classifyExact(String mode) {
        if (mode == null) return null;
        String m = mode.trim().toUpperCase(Locale.ROOT);
        return m.isEmpty() ? null : WORDS.get(m);
    }

    /** True when the loop is under closed-loop control in this mode; unrecognised = not automatic. */
    public static boolean isAutomatic(String mode) {
        ModeClass c = classify(mode);
        return c != null && c.automatic;
    }
}
