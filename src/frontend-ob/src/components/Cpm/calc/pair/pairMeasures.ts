/**
 * CHG-337 (loop types Phase 6B round 1, plan 5.2 "Calculations: pair measures with their inputs"): the pair measures of a loop
 * in a confirmed cascade, as the Calculations page lists them. Every number is the engine's (the window's `cascade` object on
 * the fused result); nothing is re-derived. The limits each one was compared with come from the read-only role defaults
 * (GET /structures/role-defaults, `pair`). The names are fixed, so the page can filter and select them before the values load.
 * CHG-430 (loop types R02 screens, R02 workstream A): a link mismatch counts as bad under its R02 code too
 * (UNEXPLAINED_DEMAND_MISMATCH); a valve shape alone is a description (muted), sticking confirmed by several checks needs a
 * look; the speed ratio says its method (authority in the tooltip), an unavailable ratio says why and is never a fault, a ratio
 * from the integral times alone never reads as a confirmed "too close"; a check a bad signal stopped reads "Not checked:
 * measurement not usable"; the pair dynamics list the usable time and the time left out by reason; modes the engine did not
 * recognise are named. A record from before R02 reads exactly as before.
 */
import type { CpmCascade, RoleDefaults } from '../../../../api/cpm/looptypes';
import { plainNumber } from '../../evidence/format';
import {
  CYCLES_WORD, FOLLOW_WORD, LINK_WORD, SHAPE_WORD, SPEED_BASIS_WORD, SPEED_RATIO_REASON, SPEED_RATIO_WORD, VP_WORD, WHO_LEADS_WORD,
  BAD_LINK_STATES, cascadeStateWord, pct, secs, unmappedModesHelp, wordOf, type LtTone,
} from '../../looptypes/cascadeWords';
import { cascadeClosure } from '../../looptypes/cascadeClosure';
import {
  INHIBITED_HELP, INHIBITED_WORD, SPEED_METHOD_WORD, eligibleTimeText, excludedTimeRows, isInhibited, speedEvidenceTip, speedUnavailableWord,
} from '../../looptypes/cascadeEvidenceWords';

export type PairMeasureId =
  | 'pair-closed' | 'pair-link' | 'pair-follow' | 'pair-speed' | 'pair-limit' | 'pair-cycles' | 'pair-leads' | 'pair-valve' | 'pair-shape';

export interface PairMeasureDef { id: PairMeasureId; name: string; /** what the number is, under the name */ sub: string; help: string }

/** The pair measures in the engine's order (the cause rules read them in this order). */
export const PAIR_MEASURES: PairMeasureDef[] = [
  // CHG-376: the number is the closed share of the time the state was known (the Cascade open KPI's value), one rule everywhere
  { id: 'pair-closed', name: 'Cascade closed', sub: 'Share of the known time', help: 'How much of the time the cascade state was known the slave took its set point from the master. Time with no data from one of the loops is left out.' },
  { id: 'pair-link', name: 'Link check', sub: 'Samples off the link', help: 'Whether the slave’s set point matches the master’s output, scaled to the slave’s range, while closed.' },
  { id: 'pair-follow', name: 'Slave follows', sub: 'Samples outside the band', help: 'Whether the slave’s PV stays close to its moving set point while closed, and how late it follows.' },
  { id: 'pair-speed', name: 'Speed ratio', sub: 'Master time / slave time', help: 'How much slower the master is than the slave. The master should be several times slower.' },
  { id: 'pair-limit', name: 'Slave at a limit', sub: 'Samples at a limit', help: 'Whether the slave’s output, or the master’s output, sat at the end of its range while closed.' },
  { id: 'pair-cycles', name: 'Cycles', sub: 'Master / slave period', help: 'The cycle period of each loop, and whether the slave cycles on its own while its set point is quiet.' },
  { id: 'pair-leads', name: 'Who leads', sub: 'Lag between the two', help: 'Which loop’s PV moves first when both move together.' },
  { id: 'pair-valve', name: 'Slave valve follows', sub: 'Samples off the output', help: 'Whether the slave’s valve position follows the slave’s output while closed.' },
  { id: 'pair-shape', name: 'Slave valve shape', sub: 'Valve check on the slave', help: 'The valve shape check on the slave, run only while its set point was quiet.' },
];

const IDS = new Set<string>(PAIR_MEASURES.map(m => m.id));
export const isPairId = (id: string | null | undefined): id is PairMeasureId => !!id && IDS.has(id.toLowerCase());
export const pairDef = (id: string): PairMeasureDef | undefined => PAIR_MEASURES.find(m => m.id === id.toLowerCase());

/** The category choice that shows only the pair measures (added to the page's category filter for a cascade member). */
export const PAIR_CATEGORY = 'Pair';

/** The pair measures the page's filters let through: search by name, the Pair or All category, no gate or result filter. */
export function pairShownIds(f: { search: string; category: string; gate: string; result: string }): PairMeasureId[] {
  if (f.gate !== 'all' || f.result !== 'all') return [];
  if (f.category !== 'All' && f.category !== PAIR_CATEGORY) return [];
  const q = f.search.trim().toLowerCase();
  return PAIR_MEASURES.filter(m => !q || [m.name, m.sub].some(t => t.toLowerCase().includes(q))).map(m => m.id);
}

export interface PairInput { label: string; value: string }
export interface PairLimit { label: string; value: string; meaning: string }
export interface PairMeasureView extends PairMeasureDef {
  /** The number as the list writes it; null when the measure has none. */
  value: string | null;
  /** CHG-430: `help` is the result's tooltip (speed authority, why a check was stopped); absent before R02. */
  result: { word: string; tone: LtTone; help?: string };
  inputs: PairInput[];
  /** The limits it was compared with; empty when the role defaults could not be read. */
  limits: PairLimit[];
  /** One plain sentence when the measure could not be resolved. */
  note?: string;
}

const UNIT_WORD: Record<string, (v: number) => string> = {
  fraction: v => pct(v),
  s: v => secs(v),
  ratio: v => plainNumber(v),
  correlation: v => plainNumber(v),
  '% of slave SP span': v => `${plainNumber(v)} % of the slave’s span`,
  '% of slave span': v => `${plainNumber(v)} % of the slave’s span`,
  'pp of output': v => `${plainNumber(v)} % of the output range`,
};

const LIMIT_LABEL: Record<string, string> = {
  closed_target_share: 'Target', cause_min_closed_share: 'Needed to judge the pair',
  link_tolerance_pct_of_span: 'Allowed offset', link_mismatch_max_share: 'Most samples off',
  follow_band_pct_of_span: 'Follow band', follow_outside_max_share: 'Most samples outside', follow_max_lag_s: 'Longest lag searched',
  speed_ratio_good: 'Good from', speed_ratio_preferred: 'Preferred', speed_ratio_poor_max: 'Too close at or below',
  limit_tolerance_pp: 'Near the end within', slave_limited_min_share: 'At a limit from',
  same_period_tolerance: 'Same period within', who_leads_min_xcorr: 'Least correlation to decide',
  vp_mismatch_pp: 'Allowed offset', vp_mismatch_min_share: 'Not following from',
  mask_full_share: 'Quiet share needed', sp_quiet_band_pct_of_span: 'Quiet band', sp_quiet_hold_s: 'Quiet for at least',
};

/** The contract's meaning without its trailing bracket (rule numbers and gate names stay off the screen). */
const plainMeaning = (m: string | undefined) => (m ?? '').replace(/\s*\([^)]*\)\s*$/, '').trim();

function limitsOf(defaults: RoleDefaults | null | undefined, keys: string[]): PairLimit[] {
  const pair = defaults?.pair;
  if (!pair) return [];
  const out: PairLimit[] = [];
  for (const k of keys) {
    const d = pair[k];
    if (!d || typeof d.value !== 'number') continue;
    const unit = UNIT_WORD[d.unit ?? ''];
    out.push({ label: LIMIT_LABEL[k] ?? k, value: unit ? unit(d.value) : `${plainNumber(d.value)}${d.unit ? ` ${d.unit}` : ''}`, meaning: plainMeaning(d.meaning) });
  }
  return out;
}

const NOT_REPORTED = { word: 'Not reported', tone: 'muted' as LtTone };
const pick = (code: string | null | undefined, table: Record<string, string>, plain: string[], warn: string[]) =>
  !code ? NOT_REPORTED : { word: wordOf(table, code), tone: (warn.includes(code) ? 'warn' : plain.includes(code) ? 'plain' : 'muted') as LtTone };
const has = (v: number | null | undefined): v is number => typeof v === 'number' && Number.isFinite(v);
const num = (v: number | null | undefined, text: (n: number) => string) => (has(v) ? text(v) : null);
const period = (v: number | null | undefined) => (has(v) ? secs(v) : 'No cycle');

/** The speed ratio's inputs: the ratio, where it came from, and why it could not be told when it could not. */
function speedInputs(c: CpmCascade): { inputs: PairInput[]; note?: string } {
  const inputs: PairInput[] = [];
  // CHG-430 (R02 M1): the method names the basis itself, so the older "Basis" row is left out when it is there (each fact once)
  if (c.speed_estimation_method) {
    inputs.push({ label: 'Method', value: wordOf(SPEED_METHOD_WORD, c.speed_estimation_method) });
    if (c.speed_estimation_method === 'UNAVAILABLE') {
      const why = speedUnavailableWord(c.speed_unavailable_reason);
      return { inputs, note: why ? `${why}. Not a fault.` : 'No speed could be estimated. Not a fault.' };
    }
  } else if (c.speed_ratio_basis) inputs.push({ label: 'Basis', value: wordOf(SPEED_BASIS_WORD, c.speed_ratio_basis) });
  const reason = c.speed_ratio_model_reason ? wordOf(SPEED_RATIO_REASON, c.speed_ratio_model_reason) : null;
  // the integral times stood in: the model pair's own state says why the models were not used
  if (c.speed_ratio_basis === 'INTEGRAL_TIME' && c.speed_ratio_model_state) {
    inputs.push({ label: 'From the models', value: [wordOf(SPEED_RATIO_WORD, c.speed_ratio_model_state), reason].filter(Boolean).join(' · ') });
  }
  const note = c.speed_ratio_state === 'NOT_RESOLVABLE' ? (reason ?? 'The two speeds could not be told apart.') : undefined;
  return { inputs, note };
}

/** CHG-430 (R02 M1): the speed ratio's result - unavailable is muted (never a fault); "too close" needs a look only when the
 * evidence can confirm it (an identified model with both models validated). */
function speedResult(c: CpmCascade): PairMeasureView['result'] {
  const help = speedEvidenceTip(c) ?? undefined;
  if (c.speed_estimation_method === 'UNAVAILABLE') return { word: 'Unavailable', tone: 'muted', help };
  const base = pick(c.speed_ratio_state, SPEED_RATIO_WORD, ['GOOD', 'ACCEPTABLE'], ['POOR']);
  if (c.speed_ratio_state === 'POOR' && c.speed_evidence_authority && c.speed_evidence_authority !== 'CONFIRMING')
    return { word: 'Possibly too close', tone: 'muted', help };
  return help ? { ...base, help } : base;
}

/** CHG-430 (R02 H9): the time the pair dynamics read, and the time left out by reason (records before R02: nothing). */
function dynamicsInputs(c: CpmCascade): PairInput[] {
  const usable = eligibleTimeText(c);
  return [...(usable ? [{ label: 'Usable time', value: usable }] : []), ...excludedTimeRows(c)];
}

/** CHG-430 (R02 H1): a check a bad signal stopped reads so, whatever its old code said. */
const stopped = (c: CpmCascade, id: PairMeasureId, r: PairMeasureView['result']): PairMeasureView['result'] =>
  isInhibited(c, id) ? { word: INHIBITED_WORD, tone: 'muted', help: INHIBITED_HELP } : r;

/** Every pair measure of the window, with its inputs and the limits it was compared with. */
export function pairViews(c: CpmCascade, defaults?: RoleDefaults | null): PairMeasureView[] {
  const closed = c.closed_share ?? c.state_shares?.CLOSED ?? null;
  const closure = cascadeClosure({ shares: c.state_shares, closedShare: closed, dominantState: c.dominant_state });
  const shares = Object.entries(c.state_shares ?? {})
    .filter((e): e is [string, number] => has(e[1]) && e[1] > 0)
    .sort((a, b) => b[1] - a[1])
    .map(([s, v]) => ({ label: cascadeStateWord(s), value: pct(v) }));
  const speed = speedInputs(c);
  const dynamics = dynamicsInputs(c);
  const unmapped = unmappedModesHelp(c.unmapped_modes);
  const limited = c.slave_limited == null ? NOT_REPORTED
    : c.slave_limited ? { word: 'At a limit', tone: 'warn' as LtTone } : { word: 'Within range', tone: 'plain' as LtTone };
  const cycles = !c.slave_cycles_alone ? NOT_REPORTED
    : c.slave_cycles_alone === 'TRUE' ? { word: 'Slave cycles on its own', tone: 'warn' as LtTone }
      : c.slave_cycles_alone === 'FALSE' ? { word: 'Not on its own', tone: 'plain' as LtTone } : { word: wordOf(CYCLES_WORD, c.slave_cycles_alone), tone: 'muted' as LtTone };
  const views: Record<PairMeasureId, Omit<PairMeasureView, keyof PairMeasureDef>> = {
    'pair-closed': {
      value: num(closure.closedOfKnown, pct),
      result: closure.closedOfKnown != null ? { word: closure.word, tone: closure.tone } : NOT_REPORTED,
      inputs: [...shares, ...(has(c.samples) ? [{ label: 'Samples', value: c.samples.toLocaleString('en-GB') }] : [])],
      limits: limitsOf(defaults, ['closed_target_share', 'cause_min_closed_share']),
      note: unmapped ?? undefined,
    },
    'pair-link': {
      value: num(c.link_mismatch_share, pct),
      result: pick(c.link_state, LINK_WORD, ['OK'], BAD_LINK_STATES),   // CHG-430: the R02 code is a bad link too
      inputs: [{ label: 'Samples off the link', value: pct(c.link_mismatch_share) }],
      limits: limitsOf(defaults, ['link_tolerance_pct_of_span', 'link_mismatch_max_share']),
      note: c.link_state === 'NOT_RESOLVABLE' ? 'The slave’s range is not set in the Loop Registry.' : undefined,
    },
    'pair-follow': {
      value: num(c.follow_outside_share, pct),
      result: stopped(c, 'pair-follow', pick(c.follow_state, FOLLOW_WORD, ['FOLLOWS'], ['NOT_FOLLOWING'])),
      inputs: [{ label: 'Samples outside the band', value: pct(c.follow_outside_share) }, { label: 'Slave lag', value: secs(c.follow_lag_s) }, ...dynamics],
      limits: limitsOf(defaults, ['follow_band_pct_of_span', 'follow_outside_max_share', 'follow_max_lag_s']),
    },
    'pair-speed': {
      value: num(c.speed_ratio, v => plainNumber(v, 2)),
      result: speedResult(c),
      inputs: [{ label: 'Speed ratio', value: has(c.speed_ratio) ? plainNumber(c.speed_ratio, 2) : '—' }, ...speed.inputs],
      limits: limitsOf(defaults, ['speed_ratio_good', 'speed_ratio_preferred', 'speed_ratio_poor_max']),
      note: speed.note,
    },
    'pair-limit': {
      value: num(c.slave_limited_share, pct),
      result: stopped(c, 'pair-limit', limited),
      inputs: [{ label: 'Samples at a limit', value: pct(c.slave_limited_share) }],
      limits: limitsOf(defaults, ['limit_tolerance_pp', 'slave_limited_min_share']),
    },
    'pair-cycles': {
      value: has(c.master_period_s) || has(c.slave_period_s) ? `${period(c.master_period_s)} / ${period(c.slave_period_s)}` : null,
      result: stopped(c, 'pair-cycles', cycles),
      inputs: [
        { label: 'Master period', value: period(c.master_period_s) },
        { label: 'Slave period', value: period(c.slave_period_s) },
        { label: 'Slave cycles on its own', value: wordOf(CYCLES_WORD, c.slave_cycles_alone) },
        ...dynamics,
      ],
      limits: limitsOf(defaults, ['same_period_tolerance']),
    },
    'pair-leads': {
      value: num(c.who_leads_lag_s, secs),
      result: stopped(c, 'pair-leads', pick(c.who_leads, WHO_LEADS_WORD, ['MASTER', 'SLAVE'], [])),
      inputs: [{ label: 'Lag', value: secs(c.who_leads_lag_s) }, ...dynamics],
      limits: limitsOf(defaults, ['who_leads_min_xcorr', 'follow_max_lag_s']),
    },
    'pair-valve': {
      value: num(c.slave_vp_mismatch_share, pct),
      result: stopped(c, 'pair-valve', pick(c.slave_vp_state, VP_WORD, ['VP_FOLLOWS'], ['VP_NOT_FOLLOWING'])),
      inputs: [{ label: 'Samples off the output', value: pct(c.slave_vp_mismatch_share) }],
      limits: limitsOf(defaults, ['vp_mismatch_pp', 'vp_mismatch_min_share']),
      note: c.slave_vp_state === 'NO_VP' ? 'The slave has no valve position signal.' : undefined,
    },
    'pair-shape': {
      value: null,
      // CHG-430 (R02 H6): a shape alone is a description (muted); sticking confirmed by several checks needs a look
      result: stopped(c, 'pair-shape', pick(c.slave_shape_state, SHAPE_WORD, ['NO_SHAPE'], ['STICTION_QUALIFIED'])),
      inputs: [{ label: 'Slave set point quiet', value: pct(c.sp_quiet_share) }, ...dynamics],
      limits: limitsOf(defaults, ['mask_full_share', 'sp_quiet_band_pct_of_span', 'sp_quiet_hold_s']),
      note: c.slave_shape_state === 'NOT_EVALUATED' ? 'Checked only when the set point was quiet long enough and no earlier cause was found.' : undefined,
    },
  };
  return PAIR_MEASURES.map(d => ({ ...d, ...views[d.id] }));
}
