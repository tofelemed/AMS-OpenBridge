/**
 * CHG-331 (loop types Phase 6B round 1): the one place the loop pages turn the engine's cascade, pair and device-health codes
 * into plain words (owner rule: no backend terms on screen; detail in tooltips). Tones are the app's pill tones (cpm-pill
 * --warn / --muted / plain): normal is neutral, never green (owner rule, as for the mode lane), a state that needs a look is
 * amber. Signal colours and gate marks are NOT chosen here: pages keep using --signal-* and GateBadge / gateMark.
 */
import type { CascadeState, PairCause } from '../../../api/cpm/looptypes';

export type LtTone = 'plain' | 'muted' | 'warn';

export const CASCADE_STATE_WORD: Record<CascadeState, string> = {
  CLOSED: 'Cascade closed',
  MASTER_MANUAL: 'Master in manual',
  MASTER_NOT_CONTROLLING: 'Master not controlling',
  OPEN: 'Cascade open',
  OPEN_SLAVE_MANUAL: 'Slave in manual',
  PRIMARY_DIRECT: 'Master drives the valve',
  SLAVE_NOT_CONTROLLING: 'Slave not controlling',
  UNKNOWN: 'Cascade state unknown',
};

/** One sentence per state, for the tooltip. */
export const CASCADE_STATE_HELP: Record<CascadeState, string> = {
  CLOSED: 'The slave follows the master’s output as its set point.',
  MASTER_MANUAL: 'The master is in manual: the slave follows the operator’s value.',
  MASTER_NOT_CONTROLLING: 'The master is not controlling (initialisation, tracking or out of service).',
  OPEN: 'The slave runs on its own set point, so the master waits.',
  OPEN_SLAVE_MANUAL: 'The slave is in manual, so the master waits.',
  PRIMARY_DIRECT: 'The master’s output goes straight to the valve; the slave is bypassed.',
  SLAVE_NOT_CONTROLLING: 'The slave is not controlling (initialisation, tracking or out of service).',
  UNKNOWN: 'No recent data from one of the two loops.',
};

export const cascadeStateWord = (s: string | null | undefined): string =>
  CASCADE_STATE_WORD[(s ?? 'UNKNOWN') as CascadeState] ?? CASCADE_STATE_WORD.UNKNOWN;
export const cascadeStateHelp = (s: string | null | undefined): string =>
  CASCADE_STATE_HELP[(s ?? 'UNKNOWN') as CascadeState] ?? CASCADE_STATE_HELP.UNKNOWN;
/** Closed is normal (neutral); unknown is muted; every other state needs a look. */
export const cascadeStateTone = (s: string | null | undefined): LtTone =>
  s === 'CLOSED' ? 'plain' : !s || s === 'UNKNOWN' ? 'muted' : 'warn';

/**
 * CHG-376: the engine's cause CASCADE_NOT_CLOSED (closed < 90 % of the window: the pair is not judged) in words that cannot
 * contradict the closed share the header shows (looptypes/cascadeClosure, the one rule for closed time).
 */
export const NOT_CLOSED_CAUSE_WORD = 'Closed too little to judge the pair';
export const NOT_CLOSED_CAUSE_HELP = 'The pair is judged only when the cascade is closed at least 90 % of the window.';

/** The cause of a pair problem, naming the loop it sits on. */
export function causeWords(cause: string | null | undefined, causeLoop?: string | null): string {
  const on = causeLoop ? ` (${causeLoop})` : '';
  switch (cause as PairCause) {
    case 'INSTRUMENT': return `Instrument fault${on}`;
    case 'CASCADE_NOT_CLOSED': return NOT_CLOSED_CAUSE_WORD;   // CHG-376: never "not closed" beside a closed share
    case 'SLAVE_VALVE': return `Slave valve${on}`;
    case 'SLAVE_CYCLES': return `Slave cycles on its own${on}`;
    case 'SLAVE_LIMITED_OR_NOT_FOLLOWING': return `Slave at a limit or not following${on}`;
    case 'TOO_CLOSE_IN_SPEED': return 'Master and slave too close in speed';
    case 'MASTER_TUNING_OR_DISTURBANCE': return `Master tuning or a disturbance${on}`;
    case 'NOT_DECIDED': return 'Cause not decided';
    case 'NO_PAIR_PROBLEM': return 'No pair problem';
    default: return cause ?? '—';
  }
}

/** Why a cascade member was not judged (own_exclusion) and the EXCLUDED_* diagnoses that carry it. */
export const EXCLUSION_WORD: Record<string, string> = {
  WAITING_FOR_SLAVE: 'Waiting for the slave',
  BYPASSED: 'Bypassed (master drives the valve)',
  NOT_CONTROLLING: 'Not controlling',
  COUNTED_ON_PARTNER: 'Counted on the partner loop',
};
export const exclusionWord = (e: string | null | undefined): string | null =>
  e ? EXCLUSION_WORD[e.replace(/^EXCLUDED_/, '')] ?? null : null;

export const SPEED_RATIO_WORD: Record<string, string> = {
  GOOD: 'Good', ACCEPTABLE: 'Acceptable', POOR: 'Too close', NOT_RESOLVABLE: 'Not resolvable',
};
export const SPEED_RATIO_REASON: Record<string, string> = {
  INNER_MODEL_MISSING: 'No slave model yet',
  OUTER_MODEL_MISSING: 'No master model yet',
  SAMPLES_TOO_SLOW: 'Samples too slow to tell the two speeds apart',
};
/** Where the ratio came from: the two response models, or the two integral times while no model pair exists. */
export const SPEED_BASIS_WORD: Record<string, string> = { MODEL: 'From the response models', INTEGRAL_TIME: 'From the integral times' };

export const LINK_WORD: Record<string, string> = { OK: 'Linked', CHECK_LINK_OR_SCALING: 'Check link or scaling', NOT_RESOLVABLE: 'Not resolvable' };
export const FOLLOW_WORD: Record<string, string> = { FOLLOWS: 'Follows', NOT_FOLLOWING: 'Not following', NOT_RESOLVABLE: 'Not resolvable' };
export const WHO_LEADS_WORD: Record<string, string> = { MASTER: 'Master leads', SLAVE: 'Slave leads', NOT_DECIDED: 'Not decided' };
export const VP_WORD: Record<string, string> = { VP_FOLLOWS: 'Valve follows', VP_NOT_FOLLOWING: 'Valve not following', NO_VP: 'No valve position' };
export const SHAPE_WORD: Record<string, string> = { SHAPE_FOUND: 'Valve shape found', NO_SHAPE: 'No valve shape', NOT_EVALUATED: 'Not checked' };
export const CYCLES_WORD: Record<string, string> = { TRUE: 'Yes', FALSE: 'No', NOT_RESOLVABLE: 'Not resolvable' };

/** A word from one of the tables above, the code itself when the engine sends a new one. */
export const wordOf = (table: Record<string, string>, code: string | null | undefined): string => (code ? table[code] ?? code : '—');

/** Gate rows: a check that does not apply to the loop's role (gate status NOT_APPLICABLE with NOT_APPLICABLE_FOR_ROLE). */
export const NOT_APPLICABLE_FOR_ROLE = 'Not applicable for this role';
export const notApplicableHelp = (role: string | null | undefined): string =>
  role === 'MASTER' ? 'A cascade master moves no valve: it sets the slave’s set point.'
    : role === 'SLAVE' ? 'A cascade slave takes its set point from the master.'
      : 'This check does not apply to the loop’s role in its structure.';

/** Masked checks (window rule): the check ran only on part of the window, or not at all. */
export const ROLE_MASK_WORD: Record<string, string> = {
  ROLE_MASK_CASCADE_NOT_CLOSED: 'Not checked: the cascade was not closed long enough',
  ROLE_MASK_SP_NOT_QUIET: 'Not checked: the set point moved too often',
  NOT_APPLICABLE_FOR_ROLE,
};

/** Instrument health effects (H2 HEALTH_EFFECT records). */
export const HEALTH_EFFECT_WORD: Record<string, string> = {
  WINDOW_EXCLUDED: 'No result: measurement failed',
  POSITIONER_FAILED: 'No valve finding: positioner failed',
  LIMITED: 'Result limited',
  LIMITED_BY_PARTNER: 'Limited by the partner’s device',
  NOT_CHECKED: 'Device never reported',
  FUNCTION_CHECK: 'Device in function check',
  MAINTENANCE: 'Device asks for maintenance',
  NO_COMM: 'No comm from the device',
  SHORT_FAULT: 'Short device fault',
};
export const healthEffectWord = (e: string): string => HEALTH_EFFECT_WORD[e] ?? e;

/** What a health effect changed (or would change) in the result. */
export function changedWord(c: string): string {
  if (/^G\d+$/.test(c)) return `Check ${c}`;
  return ({ diagnosis: 'Finding', severity: 'Severity', family: 'Problem kind', confidence: 'Confidence', flags: 'Notes', cascade_cause: 'Pair cause' } as Record<string, string>)[c] ?? c;
}

/** System Response (Phase 3): the new event type and censor reason in plain words. */
export const RESPONSE_WORD: Record<string, string> = {
  CASCADE_SP_STEP: 'Set-point step from the master',
  CASCADE_NOT_CLOSED: 'Cascade opened',
  SLAVE_SP_TO_PV: 'Slave set point → PV',
  INNER: 'Inner model (slave)',
  OUTER: 'Outer model (master)',
  MASTER_OP_AS_SLAVE_SP: 'Master output as the slave’s set point',
  OWN_OUTPUT: 'Own output',
  REMOTE: 'Set point from the master',
  LOCAL: 'Own set point',
};

/** A share 0..1 as "96 %"; null / NaN as "—". */
export const pct = (v: number | null | undefined, digits = 0): string =>
  typeof v === 'number' && Number.isFinite(v) ? `${(v * 100).toFixed(digits)} %` : '—';
/** Seconds as "45 s" / "3.2 min" / "1.5 h". */
export function secs(v: number | null | undefined): string {
  if (typeof v !== 'number' || !Number.isFinite(v)) return '—';
  if (v < 120) return `${v.toFixed(v < 10 ? 1 : 0)} s`;
  if (v < 7200) return `${(v / 60).toFixed(1)} min`;
  return `${(v / 3600).toFixed(1)} h`;
}
