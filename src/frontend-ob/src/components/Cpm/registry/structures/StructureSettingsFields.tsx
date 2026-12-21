/**
 * CHG-381 (loop types Phase 6B round 2b, cplm-api CHG-357 StructureSettings): the settings block of the structure form. Ratio:
 * the ratio and the very low wild flow; split range: the four split points (% of the controller output) and the band at the
 * split; override: which output the selector takes. A feedforward and a cascade have none, so nothing shows. Each field's
 * meaning is behind its ?; a value the server would refuse is said beside the field.
 * CHG-436..438 (loop types R02 SME fixes, screens UI-2; owner rule 19 Dec: same dialog, same field grid, organised fields): the
 * R02 settings in groups, each group its own row of the grid. Ratio: ratio, basis, bias · conversion or the two densities · the
 * set point limits · very low wild flow and reverse flow. Split range: how the valves are given (valve A and B, or a list of
 * valves, one at a time), the band and which valve the valve position measures · valve A · valve B, or the list
 * (SplitValvesFields). Cascade: the link bias and rate limit (optional; empty = not declared).
 * CHG-428 (loop types R02 18): the cascade's levels in the same group (empty = 2 levels).
 * CHG-452 (UI cleanup Phase 4): a ? only where a formula is explained (ratio, split points, link bias); placeholders show the
 * default value only.
 */
import React, { useId } from 'react';
import type { StructureKind } from '../../../../api/cpm/structures';
import { Toggletip } from '../../../../ui/Toggletip';
import { SELECTOR_WORD } from '../../looptypes/structureTypeWords';
import { AVAILABLE_WORD, BASIS_WORD, REVERSE_WORD, settingHelp, settingLabel, valveWord } from './settingWords';
import { settingsProblems, type SettingsDraft } from './structureSettings';
import { toListMode, toPointsMode, valveNames, type BranchDraft } from './structureSettingsR02';
import { SplitValvesFields } from './SplitValvesFields';

const PLACEHOLDER: Record<string, string> = { ratioLowWildFlow: '5 %', splitDeadBand: '2', cascadeLevels: '2' };
/** The only settings with a ?: each explains a formula. */
const HELP_KEYS = new Set(['ratio', 'branches', 'linkBias']);

/** The groups of each kind, in form order; a split range's valve rows depend on how the valves are given. */
const GROUPS: Record<StructureKind, string[][]> = {
  CASCADE: [['linkBias', 'linkRateLimit', 'cascadeLevels']],   // CHG-428: cascadeLevels
  RATIO: [['ratio', 'ratioBasis', 'ratioBias'], ['ratioConversion', 'wildDensity', 'controlledDensity'], ['ratioSpLow', 'ratioSpHigh'], ['ratioLowWildFlow', 'reverseFlow']],
  SPLIT_RANGE: [['splitMode', 'splitDeadBand', 'vpBranch'], ['aClosedAt', 'aOpenAt', 'aAvailable'], ['bClosedAt', 'bOpenAt', 'bAvailable']],
  OVERRIDE: [['selector']],
  FEEDFORWARD: [],
};

const options = (words: Record<string, string>) => Object.entries(words).map(([v, t]) => <option key={v} value={v}>{t}</option>);

export const StructureSettingsFields: React.FC<{
  kind: StructureKind;
  settings: SettingsDraft;
  /** CHG-437: a split range's list of valves; absent = the valve A / B points. */
  branches?: BranchDraft[];
  onChange: (s: SettingsDraft, branches?: BranchDraft[]) => void;
}> = ({ kind, settings, branches, onChange }) => {
  const id = useId();
  const listed = kind === 'SPLIT_RANGE' && !!branches;
  const groups = listed ? GROUPS.SPLIT_RANGE.slice(0, 1) : GROUPS[kind] ?? [];
  if (groups.length === 0) return null;
  // the first problem of a field is the one beside it
  const problems = new Map(settingsProblems(kind, settings, listed ? branches : undefined).reverse());
  const set = (k: string, v: string) => onChange({ ...settings, [k]: v }, branches);
  const setMode = (list: boolean) => {
    if (list === listed) return;
    if (list) {
      const m = toListMode(settings);
      onChange(m.settings, m.branches);
    } else onChange(toPointsMode(settings, branches ?? []), undefined);
  };

  const control = (k: string, fid: string, err: string | undefined) => {
    const v = settings[k] ?? '';
    switch (k) {
      case 'splitMode':
        return (
          <select id={fid} className="cpm-select" value={listed ? 'LIST' : 'AB'} onChange={e => setMode(e.target.value === 'LIST')}>
            <option value="AB">Valve A and valve B</option>
            <option value="LIST">List of valves</option>
          </select>
        );
      case 'selector':
      case 'ratioBasis':
        return (
          <select id={fid} className="cpm-select" value={v} onChange={e => set(k, e.target.value)}>
            <option value="">Not set</option>
            {options(k === 'selector' ? SELECTOR_WORD : BASIS_WORD)}
          </select>
        );
      case 'reverseFlow':
        return <select id={fid} className="cpm-select" value={v || 'EXCLUDE'} onChange={e => set(k, e.target.value)}>{options(REVERSE_WORD)}</select>;
      case 'aAvailable':
      case 'bAvailable':
        return <select id={fid} className="cpm-select" value={v === 'false' ? 'false' : 'true'} onChange={e => set(k, e.target.value)}>{options(AVAILABLE_WORD)}</select>;
      case 'vpBranch': {
        const names = valveNames(listed ? branches : undefined);
        const stale = v && !names.includes(v.toUpperCase()) ? [v.toUpperCase()] : [];
        return (
          <select id={fid} className={`cpm-select${err ? ' cpm-input--error' : ''}`} value={v.toUpperCase()} aria-invalid={err ? true : undefined}
            onChange={e => set(k, e.target.value)}>
            <option value="">{valveWord('')}</option>
            {[...names, ...stale].map(n => <option key={n} value={n}>{valveWord(n)}</option>)}
          </select>
        );
      }
      default:
        return (
          <input id={fid} className={`cpm-input${err ? ' cpm-input--error' : ''}`} inputMode={k === 'cascadeLevels' ? 'numeric' : 'decimal'} value={v}
            placeholder={PLACEHOLDER[k]} aria-invalid={err ? true : undefined} onChange={e => set(k, e.target.value)} />
        );
    }
  };

  const field = (k: string) => {
    const fid = `${id}-${k}`;
    const err = problems.get(k);
    const key = k === 'splitMode' ? 'branches' : k;
    const label = settingLabel(key);
    const help = HELP_KEYS.has(key) ? settingHelp(key) : '';
    return (
      <div className="cpm-field cpm-reg-field" key={k}>
        <label className="ui-field__label lt-fieldlabel" htmlFor={fid}>
          {label}
          {help && <Toggletip variant="how-to" label={label}><p>{help}</p></Toggletip>}
        </label>
        {control(k, fid, err)}
        {err && <span className="cpm-field__error">{err}</span>}
      </div>
    );
  };

  return (
    <div className="lt-settings" role="group" aria-label="Settings">
      <p className="lt-settings__title">Settings</p>
      <div className="lt-settings__groups">
        {groups.map(g => <div className="cpm-reg-form-grid" key={g.join('-')}>{g.map(field)}</div>)}
        {listed && <SplitValvesFields branches={branches!} problems={problems} onChange={b => onChange(settings, b)} />}
      </div>
    </div>
  );
};

export default StructureSettingsFields;
