/**
 * The controller-mode vocabulary the CPLM engine understands.
 *
 * CHG-260: the frontend's one copy of `contracts/mode-vocabulary/v1.json` (modeVocabulary.test.ts reads that file);
 * `Cpm/shared.tsx` re-exports `modeTrackClass` from here. The other copies: Flink `ModeVocabulary.java`, ingestion-service
 * `Pipeline/ModeVocabulary.cs`. v1 adds RCAS (automatic) and TRK, PRD, O/S, OOS (not automatic); every word recognised
 * before keeps its automatic answer.
 *
 * Why it matters on screen: the engine's auto test is binary, so anything it does not
 * recognise is simply "not auto" — the loop is excluded at Gate 1 and produces no verdict
 * at all. On the HDPE plant a wrong `mode_value_map` hid that for weeks: G0 stayed green,
 * the data looked perfect, and every loop was silently unscored. Showing the mode, and
 * what it means for analysis, is how that stays visible.
 */

/** A mode word's class (the contract's `classes`). */
export type ModeWordClass =
  | 'AUTOMATIC' | 'CASCADE' | 'REMOTE_CASCADE' | 'SUPERVISORY'
  | 'MANUAL' | 'INITIALIZATION_MANUAL' | 'TRACKING' | 'PRIMARY_DIRECT' | 'OUT_OF_SERVICE';

/** Which classes count as closed-loop control. */
export const MODE_CLASS_AUTOMATIC: Readonly<Record<ModeWordClass, boolean>> = {
  AUTOMATIC: true, CASCADE: true, REMOTE_CASCADE: true, SUPERVISORY: true,
  MANUAL: false, INITIALIZATION_MANUAL: false, TRACKING: false, PRIMARY_DIRECT: false, OUT_OF_SERVICE: false,
};

/** Every word with its class (the contract's `words`). */
export const MODE_WORDS: Readonly<Record<string, ModeWordClass>> = {
  AUTO: 'AUTOMATIC', AUT: 'AUTOMATIC', A: 'AUTOMATIC', AUTOMATIC: 'AUTOMATIC', NORMAL: 'AUTOMATIC', NORM: 'AUTOMATIC',
  CAS: 'CASCADE', CASC: 'CASCADE', CASCADE: 'CASCADE', RSP: 'CASCADE',
  RCAS: 'REMOTE_CASCADE',
  DDC: 'SUPERVISORY', SUP: 'SUPERVISORY', SUPERVISORY: 'SUPERVISORY',
  MAN: 'MANUAL', MANUAL: 'MANUAL', M: 'MANUAL', LO: 'MANUAL', LOCAL: 'MANUAL', OFF: 'MANUAL', ROUT: 'MANUAL',
  IMAN: 'INITIALIZATION_MANUAL',
  TRK: 'TRACKING', TRACK: 'TRACKING',
  PRD: 'PRIMARY_DIRECT',
  'O/S': 'OUT_OF_SERVICE', OOS: 'OUT_OF_SERVICE',
};

/** The class of a mode value: an exact word, else the engine's AUTO / CASCADE fallback; null when blank, UNKNOWN or not recognised. */
export function modeWordClass(token: string | null | undefined): ModeWordClass | null {
  if (token == null) return null;
  const m = token.trim().toUpperCase();
  if (!m || m === 'UNKNOWN') return null;
  if (Object.prototype.hasOwnProperty.call(MODE_WORDS, m)) return MODE_WORDS[m];
  if (m.includes('AUTO')) return 'AUTOMATIC';
  if (m.includes('CASCADE')) return 'CASCADE';
  return null;
}

export type ModeClass = 'auto' | 'manual' | 'unrecognised';

/** What the engine will make of this token: an automatic class, another recognised word (manual), or nothing. */
export function classifyMode(token: string): ModeClass {
  const c = modeWordClass(token);
  if (c == null) return 'unrecognised';
  return MODE_CLASS_AUTOMATIC[c] ? 'auto' : 'manual';
}

export type ModeTrackClass = 'auto' | 'manual' | 'unknown';

/**
 * The mode track's reading (Cpm/shared.tsx `classifyMode`): as the engine, plus a manual-family compound ("IMAN-TRACK")
 * shown as manual rather than neutral unknown — the track's job is to show when the loop was NOT under closed-loop control.
 */
export function modeTrackClass(mode: string | null | undefined): ModeTrackClass {
  if (mode == null) return 'unknown';
  const c = classifyMode(mode);
  if (c !== 'unrecognised') return c;
  return mode.trim().toUpperCase().includes('MAN') ? 'manual' : 'unknown';
}

/**
 * CHG-189 (owner review item 12): a stored mode token as the word an engineer says ("Auto", not "AUT"). Only tokens with one
 * meaning are named; any other token reads as stored, so a word never hides what the historian holds.
 */
const WORDS: Record<string, string> = {
  AUTO: 'Auto', AUT: 'Auto', A: 'Auto', AUTOMATIC: 'Auto',
  CAS: 'Cascade', CASC: 'Cascade', CASCADE: 'Cascade', RSP: 'Remote setpoint',
  NORMAL: 'Normal', NORM: 'Normal', SUP: 'Supervisory', SUPERVISORY: 'Supervisory',
  MAN: 'Manual', MANUAL: 'Manual', M: 'Manual', LO: 'Local', LOCAL: 'Local', OFF: 'Off', TRACK: 'Track',
  UNKNOWN: 'Unknown',
};

export function modeWord(token: string): string {
  const t = token.trim();
  return WORDS[t.toUpperCase()] ?? t;
}

export type ModeTone = 'good' | 'warn' | 'bad' | 'muted';

/**
 * Display form for a live MODE value: the mode as a word (CHG-193, sweep D6: the word Replay shows, `modeWord`), plus what it
 * means for whether this loop is scored at all. `UNKNOWN` is its own case — it means the source has never published a mode,
 * not that it sent something we could not read.
 */
export function modeLabel(value: unknown): { label: string; note: string; tone: ModeTone } {
  if (value === undefined || value === null || value === '') {
    return { label: '—', note: 'no live value, none stored', tone: 'muted' };
  }
  const token = String(value).trim().toUpperCase();
  const label = modeWord(String(value));
  if (token === 'UNKNOWN') {
    return { label, note: 'mode never published · excluded at G1', tone: 'warn' };
  }
  switch (classifyMode(token)) {
    case 'auto':
      return { label, note: 'closed loop · analysed', tone: 'good' };
    case 'manual':
      return { label, note: 'manual · excluded at G1', tone: 'warn' };
    default:
      return { label, note: 'not recognised · excluded at G1', tone: 'bad' };
  }
}
