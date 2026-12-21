/**
 * CHG-436..438 (loop types R02 SME fixes, screens UI-2): the words of the structure settings the R02 engine reads, beside the
 * Phase 6B words (components/Cpm/looptypes/structureTypeWords, which stay the source for the older keys). Ratio (R02 B, M4): the
 * bias, basis, conversion or the two densities, the set point limits and reverse flow. Split range (R02 B, M10 / H3): valve
 * available, which valve this loop's valve position measures, and the list of valves. Cascade (R02 L2): the link bias and the
 * link rate limit. One sentence each for the ?; values for reading on the structure's page.
 * CHG-428 (R02 18): the cascade's levels.
 * CHG-452 (UI cleanup Phase 4): the form shows a ? for the ratio, the split points and the link bias only, each as its formula.
 */
import { SELECTOR_WORD, SETTING_HELP, SETTING_WORD } from '../../looptypes/structureTypeWords';
import type { BranchDraft } from './structureSettingsR02';

const WORD: Record<string, string> = {
  ratioBias: 'Bias',
  ratioBasis: 'Ratio basis',
  ratioConversion: 'Conversion factor',
  wildDensity: 'Wild flow density (kg/m³)',
  controlledDensity: 'Controlled flow density (kg/m³)',
  ratioSpLow: 'Set point low limit',
  ratioSpHigh: 'Set point high limit',
  reverseFlow: 'Reverse wild flow',
  aAvailable: 'Valve A available',
  bAvailable: 'Valve B available',
  vpBranch: 'Valve position measures',
  branches: 'Valves',
  linkBias: 'Link bias',
  linkRateLimit: 'Link rate limit (per s)',
  cascadeLevels: 'Cascade levels',   // CHG-428
};

const HELP: Record<string, string> = {
  ratio: 'Set point = ratio × wild flow (× conversion) + bias',   // CHG-452
  ratioBias: 'Added to the ratio times the wild flow, in the controlled flow’s unit.',
  ratioBasis: 'What the ratio is defined on. The ratio is judged only when the basis and the bias are set.',
  ratioConversion: 'Turns the wild flow into the controlled flow’s unit. Used instead of the densities.',
  wildDensity: 'For a mass ratio on volume meters. Enter both densities, or neither.',
  controlledDensity: 'For a mass ratio on volume meters. Enter both densities, or neither.',
  ratioSpLow: 'The lowest set point the ratio can give, in the controlled flow’s unit.',
  ratioSpHigh: 'The highest set point the ratio can give, in the controlled flow’s unit.',
  reverseFlow: 'Whether a negative wild flow is judged.',
  aAvailable: 'No: bypassed or out of service.',
  bAvailable: 'No: bypassed or out of service.',
  vpBranch: 'Which valve this loop’s valve position measures. Not confirmed: the valve position is not used.',
  branches: 'Controller output % where each valve is closed and fully open',
  linkBias: 'Slave set point = master output + link bias; rate limited per s',
  linkRateLimit: 'The fastest the slave’s set point may follow the master, in the slave’s unit per second.',
  cascadeLevels: 'More than two levels is shown as "Not supported yet".',   // CHG-428
};

export const BASIS_WORD: Record<string, string> = { MASS: 'Mass', VOLUME: 'Volume', MOLAR: 'Molar' };
export const REVERSE_WORD: Record<string, string> = { EXCLUDE: 'Left out', ALLOW: 'Judged' };
export const AVAILABLE_WORD: Record<string, string> = { true: 'Yes', false: 'No' };

/** A setting's label (the R02 keys here, the older keys from the Phase 6B words). */
export const settingLabel = (k: string): string => WORD[k] ?? SETTING_WORD[k] ?? k;
/** A setting's one-sentence help for its ?. */
export const settingHelp = (k: string): string => HELP[k] ?? SETTING_HELP[k] ?? '';

/** "Valve A", or "Not confirmed" for an empty valve position branch. */
export const valveWord = (name: string | null | undefined): string => (name ? `Valve ${name}` : 'Not confirmed');

/** One valve of the list for reading: "A: 0 to 50 %", "C: 50 to 100 %, out of service". */
export const branchText = (b: { name?: unknown; closedAt?: unknown; openAt?: unknown; available?: unknown }): string =>
  `${String(b.name ?? '?')}: ${String(b.closedAt ?? '—')} to ${String(b.openAt ?? '—')} %${b.available === false ? ', out of service' : ''}`;

/** A stored setting's value for reading on the structure's page. */
export function settingText(key: string, v: unknown): string {
  if (v === null || v === undefined || v === '') return '—';
  if (key === 'branches') return Array.isArray(v) ? v.map(b => branchText((b ?? {}) as BranchDraft)).join('; ') : '—';
  if (key === 'selector') return SELECTOR_WORD[String(v).toUpperCase()] ?? String(v);
  if (key === 'ratioBasis') return BASIS_WORD[String(v).toUpperCase()] ?? String(v);
  if (key === 'reverseFlow') return REVERSE_WORD[String(v).toUpperCase()] ?? String(v);
  if (key === 'vpBranch') return valveWord(String(v));
  if (typeof v === 'boolean') return AVAILABLE_WORD[String(v)];
  const n = typeof v === 'number' ? v : Number(v);
  if (!Number.isFinite(n)) return String(v);
  if (key === 'splitDeadBand') return `${n} pp`;
  if (/^[ab](Closed|Open)At$/.test(key)) return `${n} %`;
  return String(n);
}
