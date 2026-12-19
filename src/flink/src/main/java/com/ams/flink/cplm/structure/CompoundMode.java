package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.ModeVocabulary;

import java.util.Locale;

/**
 * CHG-264 (loop types Phase 2, design section 2.1): the ACTUAL CENTUM block mode of a mode value, compound modes
 * included. CENTUM can show two modes at once, e.g. "IMAN (AUT)": the operator set AUT but the block runs in IMAN. The
 * owner-decided precedence (docs/next-release/loop-types-centum-mode-logic.md section 1) picks the one that decides
 * behaviour: O/S > IMAN > TRK > MAN > AUT > CAS > PRD > RCAS > ROUT - the first present wins.
 *
 * Words come from the one mode vocabulary ({@link ModeVocabulary}): every word of a class maps to its CENTUM word (AUTO,
 * NORMAL -> AUT; CASCADE, RSP -> CAS; ...). ROUT is the only MANUAL-class word kept apart (lowest precedence, as the
 * owner's list says). DDC / SUP / SUPERVISORY are not CENTUM block modes: they map to SUP, below ROUT.
 *
 * Used ONLY for loops in a control structure or with a declared normal mode. A standalone loop's automatic answer stays
 * {@link ModeVocabulary#isAutomatic} exactly as before (the parity rule).
 *
 * <p>R02 H5 (CHG-391, SME review R02 section 4, T03 / T47): a word is recognised only as an exact vocabulary word (whole
 * tokens of a compound value); the old "contains AUTO / CASCADE" fallback is gone, so an unmapped vendor string is UNKNOWN
 * (null here) with the reason {@link #MODE_NOT_IN_VOCABULARY}, and the raw value stays on the sample as reported. Nothing
 * is inferred from the four gateway codes (1 AUT, 2 MAN, 3 CAS, 4 IMAN): RCAS / PRD / TRK / O/S are read only when the
 * value itself says so.
 *
 * <p>R02 L1 (D01, pending): the compound precedence above is the owner's list; whether RCAS / ROUT stack above MAN / AUT /
 * CAS must come from the plant's licensed CENTUM function-block manual. Until it is supplied the order is NOT changed; at
 * Marun the gateway sends single codes, so no compound value reaches this rule today.
 */
public final class CompoundMode {

    /** CENTUM words in precedence order (the first present in a compound value wins); SUP last (not a CENTUM mode). */
    public enum Word { OS, IMAN, TRK, MAN, AUT, CAS, PRD, RCAS, ROUT, SUP }

    private CompoundMode() {
    }

    /** R02 H5: why a value has no actual mode - blank / UNKNOWN. */
    public static final String MODE_MISSING = "MODE_MISSING";
    /** R02 H5: why a value has no actual mode - no exact vocabulary word in it (never guessed from a substring). */
    public static final String MODE_NOT_IN_VOCABULARY = "MODE_NOT_IN_VOCABULARY";

    /** Why {@link #actual} gives no mode for this value; null when it gives one. */
    public static String unknownReason(String mode) {
        if (actual(mode) != null) return null;
        String m = mode == null ? "" : mode.trim().toUpperCase(Locale.ROOT);
        return m.isEmpty() || "UNKNOWN".equals(m) ? MODE_MISSING : MODE_NOT_IN_VOCABULARY;
    }

    /** The actual mode of a value; null when blank, UNKNOWN or no recognised word (an unknown word never guesses). */
    public static Word actual(String mode) {
        if (mode == null) return null;
        String m = mode.trim().toUpperCase(Locale.ROOT);
        if (m.isEmpty() || "UNKNOWN".equals(m)) return null;
        Word exact = word(m);
        if (exact != null) return exact;
        Word best = null;
        for (String token : m.split("[^A-Z0-9/]+")) {
            if (token.isEmpty()) continue;
            Word w = word(token);
            if (w == null && token.contains("/")) {
                if (token.contains("O/S")) return Word.OS;                // the highest precedence: nothing beats it
                for (String part : token.split("/")) {
                    Word p = word(part);
                    if (p != null && (best == null || p.ordinal() < best.ordinal())) best = p;
                }
                continue;
            }
            if (w != null && (best == null || w.ordinal() < best.ordinal())) best = w;
        }
        return best;                                              // R02 H5: no substring fallback (unknown, not guessed)
    }

    /** One word (no separators): its CENTUM word, or null. */
    static Word word(String token) {
        if (token == null || token.isEmpty()) return null;
        if ("O/S".equals(token)) return Word.OS;
        ModeVocabulary.ModeClass c = ModeVocabulary.classifyExact(token);
        return c == null ? null : fromClass(c, token);
    }

    private static Word fromClass(ModeVocabulary.ModeClass c, String token) {
        if (c == null) return null;
        switch (c) {
            case OUT_OF_SERVICE: return Word.OS;
            case INITIALIZATION_MANUAL: return Word.IMAN;
            case TRACKING: return Word.TRK;
            case MANUAL: return "ROUT".equals(token) ? Word.ROUT : Word.MAN;
            case AUTOMATIC: return Word.AUT;
            case CASCADE: return Word.CAS;
            case PRIMARY_DIRECT: return Word.PRD;
            case REMOTE_CASCADE: return Word.RCAS;
            case SUPERVISORY: return Word.SUP;
            default: return null;
        }
    }
}
