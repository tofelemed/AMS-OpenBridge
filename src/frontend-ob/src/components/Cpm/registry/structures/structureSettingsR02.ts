/**
 * CHG-436..438 (loop types R02 SME fixes, screens UI-2): the R02 structure settings as the form holds them, checked as cplm-api
 * StructureSettingsReader checks them (R02 B) so a refusal shows beside the field before saving:
 * - RATIO: bias any number; basis MASS / VOLUME / MOLAR; conversion above 0; wild and controlled density above 0, both or
 *   neither; set point low below high; reverse flow EXCLUDE / ALLOW.
 * - SPLIT_RANGE: valve A / B available yes / no; the valve position branch names one of the valves; or a list of 2 to 8 valves
 *   (unique names of 1 to 8 letters, digits or _, closed and fully open points 0..100 and not equal, available yes / no) used
 *   instead of the A / B points, never both (the form offers one at a time).
 * - CASCADE (R02 L2, engine CplmLoopStructureParser): link bias any number; link rate limit above 0 (per second).
 *   CHG-428 (R02 18): cascade levels a whole number from 2 to 6 (empty = 2 levels, not declared).
 * A problem keyed '_save' has no field of its own (an empty required point of a listed valve): it is said beside Save only.
 */
import type { SplitBranch } from '../../../../api/cpm/looptypeSettings';

export type SettingsText = Partial<Record<string, string>>;
export type Problem = [string, string];

/** One valve of the list as typed; available '' = not said (available), 'false' = bypassed or out of service. */
export interface BranchDraft { name: string; closedAt: string; openAt: string; available: string }

export const MIN_BRANCHES = 2;
export const MAX_BRANCHES = 8;
/** CHG-428: a cascade's levels (cplm-api StructureSettings.Min/MaxCascadeLevels). */
export const MIN_LEVELS = 2;
export const MAX_LEVELS = 6;

/** The words a setting may take (stored upper case). */
export const WORD_CHOICES: Record<string, string[]> = {
  selector: ['LOW', 'HIGH'], ratioBasis: ['MASS', 'VOLUME', 'MOLAR'], reverseFlow: ['EXCLUDE', 'ALLOW'],
};
export const BOOL_KEYS = ['aAvailable', 'bAvailable'];
export const TWO_VALVES = ['A', 'B'];

/** A typed number: undefined when empty, null when not a number. */
export const num = (t: string | undefined): number | null | undefined => {
  const s = (t ?? '').trim();
  if (s === '') return undefined;
  const n = Number(s.replace(',', '.'));
  return Number.isFinite(n) ? n : null;
};

const bad = (n: number | null | undefined, ok: (v: number) => boolean) => n === null || (typeof n === 'number' && !ok(n));
const isName = (s: string) => /^[A-Za-z0-9_]{1,8}$/.test(s);

export function ratioProblems(s: SettingsText, out: Problem[]): void {
  if (bad(num(s.ratioBias), () => true)) out.push(['ratioBias', 'The bias must be a number']);
  if (bad(num(s.ratioConversion), v => v > 0)) out.push(['ratioConversion', 'The conversion factor must be a number above 0']);
  const wild = num(s.wildDensity), controlled = num(s.controlledDensity);
  if (bad(wild, v => v > 0)) out.push(['wildDensity', 'The wild flow density must be a number above 0']);
  if (bad(controlled, v => v > 0)) out.push(['controlledDensity', 'The controlled flow density must be a number above 0']);
  // as cplm-api: one valid density and the other not given
  if (wild === undefined && typeof controlled === 'number' && controlled > 0) out.push(['wildDensity', 'Enter both densities, or neither']);
  if (controlled === undefined && typeof wild === 'number' && wild > 0) out.push(['controlledDensity', 'Enter both densities, or neither']);
  const low = num(s.ratioSpLow), high = num(s.ratioSpHigh);
  if (low === null) out.push(['ratioSpLow', 'The set point low limit must be a number']);
  if (high === null) out.push(['ratioSpHigh', 'The set point high limit must be a number']);
  if (typeof low === 'number' && typeof high === 'number' && low >= high) out.push(['ratioSpHigh', 'The set point low limit must be below the high limit']);
}

export function cascadeProblems(s: SettingsText, out: Problem[]): void {
  if (bad(num(s.linkBias), () => true)) out.push(['linkBias', 'The link bias must be a number']);
  if (bad(num(s.linkRateLimit), v => v > 0)) out.push(['linkRateLimit', 'The link rate limit must be a number above 0']);
  // CHG-428: as cplm-api StructureSettingsReader
  if (bad(num(s.cascadeLevels), v => Number.isInteger(v) && v >= MIN_LEVELS && v <= MAX_LEVELS))
    out.push(['cascadeLevels', `The cascade levels must be a whole number from ${MIN_LEVELS} to ${MAX_LEVELS}`]);
}

/** The problems of a list of valves, keyed `branches.<i>.<field>` (or 'branches' / '_save'). */
export function branchProblems(branches: BranchDraft[]): Problem[] {
  const out: Problem[] = [];
  if (branches.length < MIN_BRANCHES || branches.length > MAX_BRANCHES) out.push(['branches', `The list needs ${MIN_BRANCHES} to ${MAX_BRANCHES} valves`]);
  const seen = new Set<string>();
  branches.forEach((b, i) => {
    const name = b.name.trim();
    const label = name ? `Valve ${name.toUpperCase()}` : `Valve ${i + 1}`;
    if (!name) out.push(['_save', `${label} in the list needs a name`]);
    else if (!isName(name)) out.push([`branches.${i}.name`, 'A name has 1 to 8 letters, digits or _']);
    else if (seen.has(name.toUpperCase())) out.push([`branches.${i}.name`, `The name ${name.toUpperCase()} is used more than once`]);
    else seen.add(name.toUpperCase());
    const closed = num(b.closedAt), open = num(b.openAt);
    if (closed === undefined || open === undefined) out.push(['_save', `${label} needs its closed and fully open points`]);
    if (bad(closed, v => v >= 0 && v <= 100)) out.push([`branches.${i}.closedAt`, `${label} closed point must be a number from 0 to 100`]);
    if (bad(open, v => v >= 0 && v <= 100)) out.push([`branches.${i}.openAt`, `${label} open point must be a number from 0 to 100`]);
    if (typeof closed === 'number' && closed === open) out.push([`branches.${i}.openAt`, `${label} cannot be closed and fully open at the same output`]);
  });
  return out;
}

/** The valve names the valve position may name: A and B, or the list's valid names (upper case, list order). */
export function valveNames(branches: BranchDraft[] | null | undefined): string[] {
  if (!branches) return TWO_VALVES;
  const names = branches.map(b => b.name.trim().toUpperCase()).filter(isName);
  return names.filter((n, i) => names.indexOf(n) === i);
}

export function splitProblems(s: SettingsText, branches: BranchDraft[] | null | undefined, out: Problem[]): void {
  if (branches) out.push(...branchProblems(branches));
  const vp = (s.vpBranch ?? '').trim().toUpperCase();
  const valves = valveNames(branches);
  if (vp && !valves.includes(vp)) out.push(['vpBranch', `The valve position must measure one of the valves: ${valves.join(', ') || 'none named yet'}`]);
}

/** The list to send: only a list with no problem at all (cplm-api never takes a partial list). */
export function branchesOf(branches: BranchDraft[] | null | undefined): SplitBranch[] | null {
  if (!branches || branchProblems(branches).length > 0) return null;
  return branches.map(b => ({
    name: b.name.trim().toUpperCase(), closedAt: num(b.closedAt) as number, openAt: num(b.openAt) as number,
    ...(b.available === 'true' || b.available === 'false' ? { available: b.available === 'true' } : {}),
  }));
}

const text = (v: unknown): string => (typeof v === 'number' && Number.isFinite(v) ? String(v) : typeof v === 'boolean' ? String(v) : typeof v === 'string' ? v.trim() : '');

/** A stored list of valves back as text for the form; undefined when the structure has none. */
export function draftBranchesOf(parameters: Record<string, unknown> | null | undefined): BranchDraft[] | undefined {
  const list = parameters?.branches;
  if (!Array.isArray(list)) return undefined;
  return list.map(b => {
    const o = (b ?? {}) as Record<string, unknown>;
    return { name: text(o.name).toUpperCase(), closedAt: text(o.closedAt), openAt: text(o.openAt), available: text(o.available) };
  });
}

const POINT_KEYS = ['aClosedAt', 'aOpenAt', 'aAvailable', 'bClosedAt', 'bOpenAt', 'bAvailable'];
const keepVp = (s: SettingsText, valves: string[]) => (valves.includes((s.vpBranch ?? '').toUpperCase()) ? s.vpBranch : '');

/** Valve A and B points to a list: the two valves become its first rows; the points are cleared (never both sent). */
export function toListMode(s: SettingsText): { settings: SettingsText; branches: BranchDraft[] } {
  const row = (v: 'a' | 'b'): BranchDraft => ({
    name: v.toUpperCase(), closedAt: s[`${v}ClosedAt`] ?? '', openAt: s[`${v}OpenAt`] ?? '', available: s[`${v}Available`] ?? '',
  });
  const settings: SettingsText = { ...s };
  for (const k of POINT_KEYS) delete settings[k];
  return { settings, branches: [row('a'), row('b')] };
}

/** A list back to valve A and B points: its first two rows; the valve position stays only when it names A or B. */
export function toPointsMode(s: SettingsText, branches: BranchDraft[]): SettingsText {
  const [a, b] = branches;
  const settings: SettingsText = { ...s, vpBranch: keepVp(s, TWO_VALVES) };
  for (const [v, row] of [['a', a], ['b', b]] as const) {
    settings[`${v}ClosedAt`] = row?.closedAt ?? '';
    settings[`${v}OpenAt`] = row?.openAt ?? '';
    settings[`${v}Available`] = row?.available ?? '';
  }
  return settings;
}
