/**
 * CHG-437 (loop types R02 SME fixes, workstream B M10, screens UI-2): a split range's list of valves, used instead of the valve A
 * and B points. The structure pages' small table (lt-mini): each valve's name, the controller output (%) where it is closed and
 * fully open, and whether it is available; Remove (never below 2 valves) and "+ Add valve" (up to 8), as "+ Add competing loop"
 * does for an override. A value the server would refuse is said under its field; a missing point only beside Save.
 */
import React from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { AVAILABLE_WORD } from './settingWords';
import { MAX_BRANCHES, MIN_BRANCHES, type BranchDraft } from './structureSettingsR02';

const EMPTY: BranchDraft = { name: '', closedAt: '', openAt: '', available: '' };

export const SplitValvesFields: React.FC<{
  branches: BranchDraft[];
  /** The settings' problems by field (`branches.<i>.<field>`, 'branches'). */
  problems: Map<string, string>;
  onChange: (b: BranchDraft[]) => void;
}> = ({ branches, problems, onChange }) => {
  const set = (i: number, p: Partial<BranchDraft>) => onChange(branches.map((b, j) => (j === i ? { ...b, ...p } : b)));
  const input = (i: number, k: 'name' | 'closedAt' | 'openAt', label: string) => {
    const err = problems.get(`branches.${i}.${k}`);
    return (
      <>
        <input className={`cpm-input${err ? ' cpm-input--error' : ''}`} aria-label={label} aria-invalid={err ? true : undefined}
          inputMode={k === 'name' ? undefined : 'decimal'} maxLength={k === 'name' ? 8 : undefined} value={branches[i][k]}
          onChange={e => set(i, { [k]: e.target.value })} />
        {err && <span className="cpm-field__error">{err}</span>}
      </>
    );
  };
  return (
    <div>
      <table className="lt-mini lt-branches">
        <thead><tr><th>Valve</th><th>Closed at (%)</th><th>Fully open at (%)</th><th>Available</th><th><span className="ui-sr">Remove</span></th></tr></thead>
        <tbody>
          {/* rows have no id of their own: the name is typed in the row */}
          {branches.map((b, i) => (
            <tr key={i}>
              <td className="lt-branches__name" data-label="Valve">{input(i, 'name', `Valve ${i + 1} name`)}</td>
              <td data-label="Closed at (%)">{input(i, 'closedAt', `Valve ${i + 1} closed at`)}</td>
              <td data-label="Fully open at (%)">{input(i, 'openAt', `Valve ${i + 1} fully open at`)}</td>
              <td data-label="Available">
                <select className="cpm-select" aria-label={`Valve ${i + 1} available`} value={b.available === 'false' ? 'false' : 'true'}
                  onChange={e => set(i, { available: e.target.value })}>
                  {Object.entries(AVAILABLE_WORD).map(([v, t]) => <option key={v} value={v}>{t}</option>)}
                </select>
              </td>
              <td className="lt-mini__act">
                <ObcButton variant="flat" disabled={branches.length <= MIN_BRANCHES} onClick={() => onChange(branches.filter((_, j) => j !== i))}>Remove</ObcButton>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {problems.get('branches') && <span className="cpm-field__error">{problems.get('branches')}</span>}
      <div className="lt-addrow">
        <ObcButton variant="normal" disabled={branches.length >= MAX_BRANCHES} onClick={() => onChange([...branches, { ...EMPTY }])}>+ Add valve</ObcButton>
      </div>
    </div>
  );
};

export default SplitValvesFields;
