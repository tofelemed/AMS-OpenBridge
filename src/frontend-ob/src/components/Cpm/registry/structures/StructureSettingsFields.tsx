/**
 * CHG-381 (loop types Phase 6B round 2b, cplm-api CHG-357 StructureSettings): the settings block of the structure form. Ratio:
 * the ratio and the very low wild flow; split range: the four split points (% of the controller output) and the band at the
 * split; override: which output the selector takes. A feedforward and a cascade have none, so nothing shows. Each field's
 * meaning is behind its ?; a value the server would refuse is said beside the field.
 */
import React, { useId } from 'react';
import type { StructureKind } from '../../../../api/cpm/structures';
import { Toggletip } from '../../../../ui/Toggletip';
import { SELECTOR_WORD, SETTING_HELP, settingWord } from '../../looptypes/structureTypeWords';
import { SETTING_KEYS, settingsProblems, type SettingsDraft } from './structureSettings';

const PLACEHOLDER: Record<string, string> = { ratioLowWildFlow: 'Empty: 5 % of the range', splitDeadBand: 'Empty: 2' };

export const StructureSettingsFields: React.FC<{
  kind: StructureKind;
  settings: SettingsDraft;
  onChange: (s: SettingsDraft) => void;
}> = ({ kind, settings, onChange }) => {
  const id = useId();
  const keys = SETTING_KEYS[kind] ?? [];
  if (keys.length === 0) return null;
  const problems = new Map(settingsProblems(kind, settings));
  const set = (k: string, v: string) => onChange({ ...settings, [k]: v });
  return (
    <div className="lt-settings" role="group" aria-label="Settings">
      <p className="lt-settings__title">Settings</p>
      <div className="cpm-reg-form-grid">
        {keys.map(k => {
          const fid = `${id}-${k}`;
          const err = problems.get(k);
          return (
            <div className="cpm-field cpm-reg-field" key={k}>
              <label className="ui-field__label lt-fieldlabel" htmlFor={fid}>
                {settingWord(k)}
                <Toggletip variant="how-to" label={settingWord(k)}><p>{SETTING_HELP[k]}</p></Toggletip>
              </label>
              {k === 'selector'
                ? (
                  <select id={fid} className="cpm-select" value={settings[k] ?? ''} onChange={e => set(k, e.target.value)}>
                    <option value="">Not set</option>
                    {Object.entries(SELECTOR_WORD).map(([v, t]) => <option key={v} value={v}>{t}</option>)}
                  </select>
                )
                : (
                  <input id={fid} className={`cpm-input${err ? ' cpm-input--error' : ''}`} inputMode="decimal" value={settings[k] ?? ''}
                    placeholder={PLACEHOLDER[k]} aria-invalid={err ? true : undefined} onChange={e => set(k, e.target.value)} />
                )}
              {err && <span className="cpm-field__error">{err}</span>}
            </div>
          );
        })}
      </div>
    </div>
  );
};

export default StructureSettingsFields;
