/**
 * CHG-381 (loop types Phase 6B round 2b): the structure settings of a ratio, split range and override as the form holds them
 * (text, so an empty field stays "not entered"), checked as cplm-api checks them (StructureSettings.Check, CHG-357) so a
 * refusal shows beside the field before saving: ratio above 0; very low wild flow 0 or more; each split point 0..100 % of the
 * controller output and a valve's closed and open points not equal; the band at the split 0..10 pp; the selector LOW or HIGH.
 * Only the filled keys are sent. A feedforward and a cascade have no settings.
 * CHG-436..438 (loop types R02, screens UI-2): the R02 keys (structureSettingsR02.ts): the ratio's bias, basis, conversion or
 * densities, set point limits and reverse flow; a split range's valve available, valve position branch and list of valves (held
 * apart from the text keys, `branches`); a cascade's link bias and link rate limit. Words go upper case, yes / no as true / false.
 */
import type { StructureKind, StructureSettingsValues } from '../../../../api/cpm/structures';
import {
  BOOL_KEYS, branchesOf, cascadeProblems, num, ratioProblems, splitProblems, valveNames, WORD_CHOICES, type BranchDraft,
} from './structureSettingsR02';

export type SettingsDraft = Partial<Record<string, string>>;

/** The known keys per kind, in the order the form shows them (the contract's order). */
export const SETTING_KEYS: Record<StructureKind, string[]> = {
  CASCADE: ['linkBias', 'linkRateLimit'],
  RATIO: ['ratio', 'ratioLowWildFlow', 'ratioBias', 'ratioBasis', 'ratioConversion', 'wildDensity', 'controlledDensity', 'ratioSpLow', 'ratioSpHigh', 'reverseFlow'],
  SPLIT_RANGE: ['aClosedAt', 'aOpenAt', 'bClosedAt', 'bOpenAt', 'splitDeadBand', 'aAvailable', 'bAvailable', 'vpBranch'],
  OVERRIDE: ['selector'],
  FEEDFORWARD: [],
};

/** CHG-438: keys the form does not show but keeps through a Change (a cascade's levels: a multi-stage cascade is not supported
 * yet, no field this round). */
const KEPT: Partial<Record<StructureKind, string[]>> = { CASCADE: ['cascadeLevels'] };
const formKeys = (kind: StructureKind): string[] => [...(SETTING_KEYS[kind] ?? []), ...(KEPT[kind] ?? [])];

/** The four split points: all are needed before a split range can be confirmed (readiness says so; saving does not need them). */
export const SPLIT_POINTS = ['aClosedAt', 'aOpenAt', 'bClosedAt', 'bOpenAt'];

const POINT_WORD: Record<string, string> = {
  aClosedAt: 'Valve A closed point', aOpenAt: 'Valve A open point', bClosedAt: 'Valve B closed point', bOpenAt: 'Valve B open point',
};

/** The first problem of the typed settings, as the sentence beside the save button; null when they can be sent. */
export function settingsProblem(kind: StructureKind, s: SettingsDraft, branches?: BranchDraft[] | null): string | null {
  return settingsProblems(kind, s, branches)[0]?.[1] ?? null;
}

/** Every problem, keyed by the field it sits next to (CHG-437: a listed valve's `branches.<i>.<field>`, or '_save'). */
export function settingsProblems(kind: StructureKind, s: SettingsDraft, branches?: BranchDraft[] | null): Array<[string, string]> {
  const out: Array<[string, string]> = [];
  if (kind === 'CASCADE') cascadeProblems(s, out);   // CHG-438
  if (kind === 'RATIO') {
    const r = num(s.ratio), low = num(s.ratioLowWildFlow);
    if (r === null || (typeof r === 'number' && !(r > 0))) out.push(['ratio', 'The ratio must be a number above 0']);
    if (low === null || (typeof low === 'number' && low < 0)) out.push(['ratioLowWildFlow', 'The very low wild flow must be a number, 0 or more']);
    ratioProblems(s, out);   // CHG-436
  }
  if (kind === 'SPLIT_RANGE') {
    const v: Record<string, number> = {};
    for (const k of branches ? [] : SPLIT_POINTS) {
      const n = num(s[k]);
      if (n === undefined) continue;
      if (n === null || n < 0 || n > 100) out.push([k, `${POINT_WORD[k]} must be a number from 0 to 100`]);
      else v[k] = n;
    }
    for (const [c, o, valve] of [['aClosedAt', 'aOpenAt', 'A'], ['bClosedAt', 'bOpenAt', 'B']] as const)
      if (v[c] !== undefined && v[c] === v[o]) out.push([o, `Valve ${valve} cannot be closed and fully open at the same output`]);
    const band = num(s.splitDeadBand);
    if (band === null || (typeof band === 'number' && (band < 0 || band > 10))) out.push(['splitDeadBand', 'The band at the split must be a number from 0 to 10']);
    splitProblems(s, branches, out);   // CHG-437
  }
  if (kind === 'OVERRIDE') {
    const sel = (s.selector ?? '').trim().toUpperCase();
    if (sel && sel !== 'LOW' && sel !== 'HIGH') out.push(['selector', 'The selector must be LOW or HIGH']);
  }
  return out;
}

/** The settings to send: only the filled, valid keys of the kind; null when none (the key is then left out). CHG-436..438: words
 * upper case, yes / no as true / false, the densities only as a pair, the set point limits only when low is below high, the
 * valve position only when it names a valve; with a list of valves (`branches`) the A / B points are never sent. */
export function settingsOf(kind: StructureKind, s: SettingsDraft, branches?: BranchDraft[] | null): StructureSettingsValues | null {
  const out: StructureSettingsValues = {};
  const list = kind === 'SPLIT_RANGE' ? branches : null;
  for (const k of formKeys(kind)) {
    const t = (s[k] ?? '').trim();
    if (WORD_CHOICES[k]) {
      if (WORD_CHOICES[k].includes(t.toUpperCase())) out[k] = t.toUpperCase();
      continue;
    }
    if (BOOL_KEYS.includes(k)) {
      if (!list && (t === 'true' || t === 'false')) out[k] = t === 'true';
      continue;
    }
    if (k === 'vpBranch') {
      if (t && valveNames(list).includes(t.toUpperCase())) out[k] = t.toUpperCase();
      continue;
    }
    if (list && SPLIT_POINTS.includes(k)) continue;
    const n = num(s[k]);
    if (typeof n === 'number') out[k] = n;
  }
  if (kind === 'RATIO') {
    if (out.wildDensity === undefined || out.controlledDensity === undefined) { delete out.wildDensity; delete out.controlledDensity; }
    if (typeof out.ratioSpLow === 'number' && typeof out.ratioSpHigh === 'number' && out.ratioSpLow >= out.ratioSpHigh) { delete out.ratioSpLow; delete out.ratioSpHigh; }
  }
  const valves = branchesOf(list);
  if (valves) out.branches = valves;
  return Object.keys(out).length > 0 ? out : null;
}

/** A stored structure's settings back as text for the form (the known keys of its kind only). */
export function draftSettingsOf(kind: StructureKind, parameters: Record<string, unknown> | null | undefined): SettingsDraft {
  const out: SettingsDraft = {};
  for (const k of formKeys(kind)) {
    const v = parameters?.[k];
    if (typeof v === 'number' && Number.isFinite(v)) out[k] = String(v);
    else if (typeof v === 'boolean') out[k] = String(v);   // CHG-437: valve available
    else if (typeof v === 'string' && v.trim()) out[k] = WORD_CHOICES[k] || k === 'vpBranch' ? v.trim().toUpperCase() : v.trim();
  }
  return out;
}

/** The stored settings of a structure worth showing (known keys of its kind with a value), in form order. */
export function storedSettings(kind: StructureKind, parameters: Record<string, unknown> | null | undefined): Array<[string, unknown]> {
  // CHG-437: a split range's list of valves reads after its other settings
  const keys = kind === 'SPLIT_RANGE' ? [...SETTING_KEYS[kind], 'branches'] : SETTING_KEYS[kind] ?? [];
  return keys.filter(k => parameters?.[k] !== undefined && parameters?.[k] !== null && parameters?.[k] !== '')
    .map(k => [k, parameters![k]]);
}
