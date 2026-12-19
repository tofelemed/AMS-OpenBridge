/**
 * CHG-377 (loop types Phase 6B round 2a, plan 5.2 "Performance: normal mode per loop; role filter; pair counted once"). Pure, so
 * every rule is tested.
 * - Role: from the ONE shared structure list (membershipsByLoop, one pass), never a read per row. Master / slave only for a
 *   CONFIRMED cascade (the engine judges nothing else as a pair); a loop in no confirmed structure is a single loop; a loop in a
 *   confirmed structure of another kind (Phase 5: ratio, split range, override, feedforward) is "other" - shown under Any role
 *   only, until Phase 5 gives those kinds their own words.
 *   CHG-386 (round 2b): the judged Phase 5 roles have their own filter values - ratio (RATIO / RATIO_SLAVE), split (SPLIT_RANGE /
 *   MASTER, the controller), override (OVERRIDE / CANDIDATE), ff (FEEDFORWARD / SLAVE, the corrected loop). The members the
 *   engine judges as single loops (WILD_FLOW, VALVE_A / VALVE_B, FF_INPUT) stay under Single loop; their line still names the
 *   role. A Phase 5 option is listed only when a loop in the list has that role. "other" is left for a kind / role the
 *   screen does not know.
 * - Normal mode: the loop's declared mode and its time in it, from the heatmap row (cplm-api CHG-377); none declared = nothing.
 * - Counted on the partner: a loop the engine marked EXCLUDED_COUNTED_ON_PARTNER (or whose cascade says its problem is counted
 *   on the other loop) is judged - it is never "not assessable" and never a finding of its own here; its own finding goes to
 *   the tooltip. It leaves the "Needs attention" set (the pair's problem shows once, on the loop it is counted on).
 */
import type { CpmHeatmapLoop } from '../../../api/cpmApi';
import type { ControlStructure } from '../../../api/cpm/structures';
import { loopTypeKeysOf } from '../../../api/cpm/heatmapLoopTypes';
import { membershipsByLoop, normalModeWord, roleShort } from '../registry/structures/structureWords';
import { BAND_WORD, bandOf, diagnosisLabel, type DiagnosisBandKey } from '../vocabulary';

export type PerfRole = 'single' | 'master' | 'slave' | 'ratio' | 'split' | 'override' | 'ff' | 'other';
export type RoleFilter = '' | Exclude<PerfRole, 'other'>;

export const ROLE_FILTERS: Array<{ value: Exclude<RoleFilter, ''>; label: string; phase5?: boolean }> = [
  { value: 'single', label: 'Single loop' },
  { value: 'master', label: 'Cascade master' },
  { value: 'slave', label: 'Cascade slave' },
  { value: 'ratio', label: 'Ratio loop', phase5: true },
  { value: 'split', label: 'Split-range controller', phase5: true },
  { value: 'override', label: 'Competing loop (override)', phase5: true },
  { value: 'ff', label: 'Corrected loop (feedforward)', phase5: true },
];

export const parseRoleFilter = (v: string | null): RoleFilter =>
  (ROLE_FILTERS.some(f => f.value === v) ? v as RoleFilter : '');

/** CHG-386: the judged role of a Phase 5 membership, or null for a member judged as a single loop. */
const PHASE5_ROLE: Record<string, PerfRole> = {
  'RATIO/RATIO_SLAVE': 'ratio', 'SPLIT_RANGE/MASTER': 'split', 'OVERRIDE/CANDIDATE': 'override', 'FEEDFORWARD/SLAVE': 'ff',
};
const PHASE5_SINGLE = new Set(['RATIO/WILD_FLOW', 'SPLIT_RANGE/VALVE_A', 'SPLIT_RANGE/VALVE_B', 'FEEDFORWARD/FF_INPUT']);
function roleOf(m: { kind: string; role: string } | null): PerfRole {
  if (!m) return 'single';
  if (m.kind === 'CASCADE') return m.role === 'MASTER' ? 'master' : m.role === 'SLAVE' ? 'slave' : 'other';
  const key = `${m.kind}/${m.role}`;
  return PHASE5_ROLE[key] ?? (PHASE5_SINGLE.has(key) ? 'single' : 'other');
}

export interface PerfLoopType {
  role: PerfRole;
  /** The structure kind and the member role (for the words), when in a confirmed structure. */
  kind: string | null;
  memberRole: string | null;
  partner: string | null;
  normalMode: string | null;
  normalModePct: number | null;
  /** The loop the problem is counted on, when it is not this loop; null otherwise. */
  countedOn: string | null;
  /** This loop's own finding, kept while its problem is counted on the partner. */
  ownFinding: string | null;
}

const COUNTED = 'COUNTED_ON_PARTNER';
const same = (a: string | null | undefined, b: string | null | undefined) => !!a && !!b && a.toUpperCase() === b.toUpperCase();

/** The loop-type facts of every row, keyed by the upper-case loop id. */
export function perfLoopTypes(rows: CpmHeatmapLoop[], structures: ControlStructure[] | undefined, now = Date.now()): Map<string, PerfLoopType> {
  const byLoop = membershipsByLoop(structures ?? [], now);
  const out = new Map<string, PerfLoopType>();
  for (const row of rows) {
    const key = row.loopId.toUpperCase();
    const confirmed = (byLoop.get(key) ?? []).filter(m => !m.waiting);
    const m = confirmed.find(x => x.kind === 'CASCADE')
      ?? confirmed.find(x => !!PHASE5_ROLE[`${x.kind}/${x.role}`]) ?? confirmed[0] ?? null;
    const role = roleOf(m);
    const k = loopTypeKeysOf(row);
    const c = k.cascade;
    const own = (c?.own_exclusion ?? '').replace(/^EXCLUDED_/, '');
    const marked = (row.diagnosis ?? '').toUpperCase() === `EXCLUDED_${COUNTED}` || own === COUNTED;
    const countedOn = marked
      ? [c?.counted_on_loop_id, c?.partner_loop_id, m?.partners[0]].find(id => id && !same(id, row.loopId)) ?? null
      : null;
    out.set(key, {
      role, kind: m?.kind ?? null, memberRole: m?.role ?? null, partner: c?.partner_loop_id ?? m?.partners[0] ?? null,
      normalMode: k.normalMode ?? null, normalModePct: k.normalModePct ?? null,
      countedOn: marked ? countedOn ?? 'the partner loop' : null,
      ownFinding: marked && c?.own_diagnosis ? diagnosisLabel(c.own_diagnosis) : null,
    });
  }
  return out;
}

export const matchesRole = (t: PerfLoopType | undefined, f: RoleFilter): boolean => !f || (t?.role ?? 'single') === f;

/** Counts per role over the rows (the dropdown names them). */
export function roleCounts(rows: CpmHeatmapLoop[], types: Map<string, PerfLoopType>): Record<Exclude<RoleFilter, ''>, number> {
  const n = { single: 0, master: 0, slave: 0, ratio: 0, split: 0, override: 0, ff: 0 };
  for (const r of rows) {
    const role = types.get(r.loopId.toUpperCase())?.role ?? 'single';
    if (role !== 'other') n[role] += 1;
  }
  return n;
}

/** The sub-line under the loop id: "Cascade slave · Normal mode Cascade"; null for a single loop with no declared mode. */
export function loopTypeLine(t: PerfLoopType | undefined): { text: string; title: string } | null {
  if (!t) return null;
  // CHG-386: a Phase 5 member judged as a single loop (wild flow, valve, feedforward input) still names its role
  const roleText = t.kind && t.memberRole && (t.role !== 'single' || t.kind !== 'CASCADE')
    ? (t.kind === 'CASCADE' ? `Cascade ${roleShort(t.kind, t.memberRole).toLowerCase()}` : roleShort(t.kind, t.memberRole))
    : null;
  const modeText = t.normalMode ? `Normal mode ${normalModeWord(t.normalMode)}` : null;
  if (!roleText && !modeText) return null;
  const title = [
    roleText && t.partner ? `${roleText}, with ${t.partner}.` : null,
    modeText ? `Normally runs in ${normalModeWord(t.normalMode)}${typeof t.normalModePct === 'number'
      ? `; in it ${Math.round(t.normalModePct * 100)} % of this window` : ''}.` : null,
  ].filter(Boolean).join(' ');
  return { text: [roleText, modeText].filter(Boolean).join(' · '), title };
}

/** The tooltip of a loop counted on its partner. */
export const countedTitle = (t: PerfLoopType): string =>
  `This loop was judged. Its problem is one problem of the pair, counted once on ${t.countedOn}.`
  + (t.ownFinding ? ` Its own finding: ${t.ownFinding}.` : '');

// ── the Result filter gains one band ─────────────────────────────────────────

export type ResultBand = DiagnosisBandKey | 'COUNTED';
export const RESULT_BAND_WORD: Record<ResultBand, string> = { ...BAND_WORD, COUNTED: 'Counted on the partner loop' };
/** The result band of a row: a loop counted on its partner is its own band, never "Excluded". */
export const resultBandOf = (row: CpmHeatmapLoop, t: PerfLoopType | undefined): ResultBand =>
  (t?.countedOn ? 'COUNTED' : bandOf(row.diagnosis));
