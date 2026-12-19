/**
 * CHG-381 (loop types Phase 6B round 2b): the structure settings of a ratio, split range and override as the form holds them
 * (text, so an empty field stays "not entered"), checked as cplm-api checks them (StructureSettings.Check, CHG-357) so a
 * refusal shows beside the field before saving: ratio above 0; very low wild flow 0 or more; each split point 0..100 % of the
 * controller output and a valve's closed and open points not equal; the band at the split 0..10 pp; the selector LOW or HIGH.
 * Only the filled keys are sent. A feedforward and a cascade have no settings.
 */
import type { StructureKind, StructureSettingsValues } from '../../../../api/cpm/structures';

export type SettingsDraft = Partial<Record<string, string>>;

/** The known keys per kind, in the order the form shows them (the contract's order). */
export const SETTING_KEYS: Record<StructureKind, string[]> = {
  CASCADE: [],
  RATIO: ['ratio', 'ratioLowWildFlow'],
  SPLIT_RANGE: ['aClosedAt', 'aOpenAt', 'bClosedAt', 'bOpenAt', 'splitDeadBand'],
  OVERRIDE: ['selector'],
  FEEDFORWARD: [],
};

/** The four split points: all are needed before a split range can be confirmed (readiness says so; saving does not need them). */
export const SPLIT_POINTS = ['aClosedAt', 'aOpenAt', 'bClosedAt', 'bOpenAt'];

const POINT_WORD: Record<string, string> = {
  aClosedAt: 'Valve A closed point', aOpenAt: 'Valve A open point', bClosedAt: 'Valve B closed point', bOpenAt: 'Valve B open point',
};

const num = (t: string | undefined): number | null | undefined => {
  const s = (t ?? '').trim();
  if (s === '') return undefined;
  const n = Number(s.replace(',', '.'));
  return Number.isFinite(n) ? n : null;
};

/** The first problem of the typed settings, as the sentence beside the save button; null when they can be sent. */
export function settingsProblem(kind: StructureKind, s: SettingsDraft): string | null {
  return settingsProblems(kind, s)[0]?.[1] ?? null;
}

/** Every problem, keyed by the field it sits next to. */
export function settingsProblems(kind: StructureKind, s: SettingsDraft): Array<[string, string]> {
  const out: Array<[string, string]> = [];
  if (kind === 'RATIO') {
    const r = num(s.ratio), low = num(s.ratioLowWildFlow);
    if (r === null || (typeof r === 'number' && !(r > 0))) out.push(['ratio', 'The ratio must be a number above 0']);
    if (low === null || (typeof low === 'number' && low < 0)) out.push(['ratioLowWildFlow', 'The very low wild flow must be a number, 0 or more']);
  }
  if (kind === 'SPLIT_RANGE') {
    const v: Record<string, number> = {};
    for (const k of SPLIT_POINTS) {
      const n = num(s[k]);
      if (n === undefined) continue;
      if (n === null || n < 0 || n > 100) out.push([k, `${POINT_WORD[k]} must be a number from 0 to 100`]);
      else v[k] = n;
    }
    for (const [c, o, valve] of [['aClosedAt', 'aOpenAt', 'A'], ['bClosedAt', 'bOpenAt', 'B']] as const)
      if (v[c] !== undefined && v[c] === v[o]) out.push([o, `Valve ${valve} cannot be closed and fully open at the same output`]);
    const band = num(s.splitDeadBand);
    if (band === null || (typeof band === 'number' && (band < 0 || band > 10))) out.push(['splitDeadBand', 'The band at the split must be a number from 0 to 10']);
  }
  if (kind === 'OVERRIDE') {
    const sel = (s.selector ?? '').trim().toUpperCase();
    if (sel && sel !== 'LOW' && sel !== 'HIGH') out.push(['selector', 'The selector must be LOW or HIGH']);
  }
  return out;
}

/** The settings to send: only the filled, valid keys of the kind; null when none (the key is then left out). */
export function settingsOf(kind: StructureKind, s: SettingsDraft): StructureSettingsValues | null {
  const out: StructureSettingsValues = {};
  for (const k of SETTING_KEYS[kind] ?? []) {
    if (k === 'selector') {
      const sel = (s.selector ?? '').trim().toUpperCase();
      if (sel === 'LOW' || sel === 'HIGH') out.selector = sel;
      continue;
    }
    const n = num(s[k]);
    if (typeof n === 'number') out[k] = n;
  }
  return Object.keys(out).length > 0 ? out : null;
}

/** A stored structure's settings back as text for the form (the known keys of its kind only). */
export function draftSettingsOf(kind: StructureKind, parameters: Record<string, unknown> | null | undefined): SettingsDraft {
  const out: SettingsDraft = {};
  for (const k of SETTING_KEYS[kind] ?? []) {
    const v = parameters?.[k];
    if (typeof v === 'number' && Number.isFinite(v)) out[k] = String(v);
    else if (typeof v === 'string' && v.trim()) out[k] = k === 'selector' ? v.trim().toUpperCase() : v.trim();
  }
  return out;
}

/** The stored settings of a structure worth showing (known keys of its kind with a value), in form order. */
export function storedSettings(kind: StructureKind, parameters: Record<string, unknown> | null | undefined): Array<[string, unknown]> {
  return (SETTING_KEYS[kind] ?? []).filter(k => parameters?.[k] !== undefined && parameters?.[k] !== null && parameters?.[k] !== '')
    .map(k => [k, parameters![k]]);
}
