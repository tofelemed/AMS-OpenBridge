/**
 * CHG-338 (loop types Phase 6B round 1, Phase 2 design 2.8): the read-only settings per role (GET /structures/role-defaults,
 * the contract contracts/loop-roles/v1.json) in plain words for Gate Configuration. Check and rule codes become words (the code
 * only in a tooltip, never on screen); a threshold reads with its unit ("95 %", "600 s"); its meaning loses the engine
 * references in brackets ("(the G1 pass share)"). The roles a confirmed structure can use in this release come first; the
 * others are listed as not used yet.
 */
import type { RoleDefaultsRole, RoleDefaultValue } from '../../../api/cpm/looptypes';
import { kindWord, roleWord } from '../registry/structures/structureWords';

/** The nine check groups of the contract, as the gate pages name them. */
export const CHECK_ORDER = ['MODE', 'SP_BEHAVIOUR', 'REGION_LIMITS', 'CONTROL_ERROR', 'EFFORT', 'OSCILLATION', 'VALVE_SHAPE', 'RESPONSE', 'INTERACTION'];
export const CHECK_WORD: Record<string, string> = {
  MODE: 'Time in normal mode',
  SP_BEHAVIOUR: 'Set-point behaviour',
  REGION_LIMITS: 'Operating region and output limits',
  CONTROL_ERROR: 'Control error',
  EFFORT: 'Controller effort',
  OSCILLATION: 'Oscillation',
  VALVE_SHAPE: 'Valve (stiction, shape, position)',
  RESPONSE: 'Response to set-point changes',
  INTERACTION: 'Interaction with other loops',
};
export const checkWord = (c: string): string => CHECK_WORD[c] ?? c.charAt(0) + c.slice(1).toLowerCase().replace(/_/g, ' ');

/** How a check counts for the role. */
export const RULE_WORD: Record<string, string> = {
  AS_TODAY: 'As for a single loop',
  OFF: 'Off',
  WHILE_CLOSED: 'While the cascade is closed',
  WHILE_SP_QUIET: 'While the set point is quiet',
  PAIR: 'For the pair',
  PHASE_3: 'By role',
  PHASE_5: 'As for a single loop, for now',
};
export const RULE_HELP: Record<string, string> = {
  AS_TODAY: 'Judged exactly as for a loop in no structure.',
  OFF: 'Does not apply to this role: never passed or failed, never changes the result.',
  WHILE_CLOSED: 'Counts only while the cascade is closed.',
  WHILE_SP_QUIET: 'Counts only while the slave’s set point stays steady.',
  PAIR: 'Judged for the two loops together; the cause names the loop that owns the problem.',
  PHASE_3: 'The slave’s response comes from the set-point steps of the master; the master’s from its own output, while the cascade is closed.',
  PHASE_5: 'Changes when this structure type can be confirmed; until then it is judged as for a single loop.',
};
export const ruleWord = (r: string | null | undefined): string => (r ? RULE_WORD[r] ?? r : '—');

/** Who a role's settings apply to. */
const APPLIES_TO: Record<string, string> = {
  'CASCADE/MASTER': 'Cascade masters (outer loops)',
  'CASCADE/SLAVE': 'Cascade slaves (inner loops)',
  'RATIO/RATIO_SLAVE': 'Ratio loops',
  'SPLIT_RANGE/VALVE_A': 'Split-range loops (valve A)',
  'OVERRIDE/CANDIDATE': 'Competing loops of an override',
  'FEEDFORWARD/FF_INPUT': 'Feedforward inputs',
};

export interface RoleView {
  key: string;
  kind: string;
  role: string;
  /** "Cascade · Master (outer loop)" */
  title: string;
  appliesTo: string;
  /** Used by the engine in this release (a confirmed cascade); the others wait for a later release. */
  inUse: boolean;
  normalMode: string | null;
  checks: Array<{ check: string; rule: string }>;
  note: string | null;
}

/** Notes written for the later roles name the build plan ("Listed for Phase 5"): not page text. */
const planNote = (n: string) => /\bphase\s*\d/i.test(n);

export function roleViews(roles: Record<string, RoleDefaultsRole> | undefined): RoleView[] {
  return Object.entries(roles ?? {}).map(([key, r]) => {
    const [kind, role = ''] = key.split('/');
    const checks = Object.entries(r.checks ?? {})
      .sort(([a], [b]) => rank(a) - rank(b))
      .map(([check, rule]) => ({ check, rule }));
    return {
      key, kind, role,
      title: `${kindWord(kind)} · ${roleWord(kind, role)}`,
      appliesTo: APPLIES_TO[key] ?? `${kindWord(kind)} · ${roleWord(kind, role)}`,
      inUse: (r.engine_phase ?? 0) < 5,
      normalMode: r.normal_mode_default ?? null,
      checks,
      note: r.note && !planNote(r.note) ? r.note : null,
    };
  }).sort((a, b) => Number(b.inUse) - Number(a.inUse) || order(a.key) - order(b.key));
}
const rank = (c: string) => { const i = CHECK_ORDER.indexOf(c); return i < 0 ? 99 : i; };
const order = (k: string) => { const i = Object.keys(APPLIES_TO).indexOf(k); return i < 0 ? 99 : i; };

/** The cascade role defaults that apply to a loop's role: "CASCADE/SLAVE" for a slave. */
export const roleKey = (kind: string, role: string): string => `${kind}/${role}`.toUpperCase();

// ── pair thresholds ──────────────────────────────────────────────────────────

/** Each threshold by name; the server's meaning (cleaned) goes in the tooltip. */
export const PAIR_WORD: Record<string, string> = {
  closed_target_share: 'Cascade closed: target share',
  cause_min_closed_share: 'Closed share needed to name a pair cause',
  role_judged_min_share: 'Share needed to judge a loop by its role',
  mask_full_share: 'Share needed for a check that counts only part of the time',
  link_tolerance_pct_of_span: 'Link check: allowed distance',
  link_mismatch_max_share: 'Link check: share outside allowed',
  follow_band_pct_of_span: 'Slave follows: band',
  follow_outside_max_share: 'Slave follows: share outside allowed',
  follow_max_lag_s: 'Longest lag searched',
  speed_ratio_good: 'Speed ratio: good from',
  speed_ratio_preferred: 'Speed ratio: preferred',
  speed_ratio_poor_max: 'Speed ratio: too close up to',
  limit_tolerance_pp: 'At a limit: distance from the range end',
  slave_limited_min_share: 'Slave at a limit: share',
  sp_quiet_band_pct_of_span: 'Quiet set point: band',
  sp_quiet_hold_s: 'Quiet set point: hold time',
  instrument_bad_share: 'Measurement not valid: bad share',
  same_period_tolerance: 'Same oscillation period: tolerance',
  partner_max_age_s: 'Oldest partner sample used',
  who_leads_min_xcorr: 'Who leads: correlation needed',
  vp_mismatch_pp: 'Slave valve: allowed distance from the output',
  vp_mismatch_min_share: 'Slave valve: share outside allowed',
};
export const pairWord = (k: string): string => PAIR_WORD[k] ?? k.replace(/_/g, ' ');

const UNIT_WORD: Record<string, string> = {
  '% of slave SP span': '% of the slave set-point range',
  '% of slave span': '% of the slave range',
  'pp of output': 'points of output',
};

/** "95 %", "1 % of the slave set-point range", "600 s", "4", "5 points of output". */
export function pairValue(v: RoleDefaultValue): string {
  const n = (x: number) => (Number.isInteger(x) ? String(x) : String(Number(x.toFixed(3))));
  switch (v.unit) {
    case 'fraction': return `${n(v.value * 100)} %`;
    case 's': return `${n(v.value)} s`;
    case 'ratio': case 'correlation': case undefined: case '': return n(v.value);
    default: return `${n(v.value)} ${UNIT_WORD[v.unit] ?? v.unit}`;
  }
}

/** The meaning without its engine references in brackets ("(the G1 pass share)", "(cause rule 6)"). */
export const pairMeaning = (m: string | null | undefined): string =>
  (m ?? '').replace(/\s*\([^)]*\b(G\d+\w*|rule|SME|NaN)\b[^)]*\)/g, '').replace(/\bSP\b/g, 'set point').trim();
