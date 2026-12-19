/**
 * CHG-383 (loop types Phase 6B round 2b): the loop form's "Structure signals" part on the Signals tab. Shown only for a loop
 * that carries extra signals for a ratio, split range, override or feedforward (its open structures, the Structure tab's draft,
 * or a signal it already has). Each is a UNS path like the paths above: empty by default ("Not mapped"), "+ add as …/<tag>.<role>"
 * fills the derived path, and what it is and when it is needed sit behind its ?. Saved with the loop as an optional tag.
 */
import React from 'react';
import type { MemberSignalRole } from '../../../../api/cpm/structures';
import { Toggletip } from '../../../../ui/Toggletip';
import { MEMBER_SIGNAL_HELP, memberSignalWord } from '../../looptypes/structureTypeWords';
import { deriveSignalPath } from '../../plantLocation';
import { shortPath } from '../signalPath';
import { Part } from './editorParts';
import { neededWord, type MemberSignalSpec } from './memberSignals';
import { SignalPathField } from './SignalPathField';
import type { FieldCheck, WizardState } from './wizardForm';

export const StructureSignalsPart: React.FC<{
  form: WizardState;
  signals: MemberSignalSpec[];
  checks: Partial<Record<MemberSignalRole, FieldCheck>>;
  onForm: (change: (f: WizardState) => WizardState) => void;
}> = ({ form, signals, checks, onForm }) => {
  if (signals.length === 0) return null;
  const loc = { site: form.site, area: form.area, unit: form.unit };
  const setSignal = (role: MemberSignalRole, value: string) =>
    onForm(f => ({ ...f, memberSignals: { ...(f.memberSignals ?? {}), [role]: value } }));
  return (
    <Part title="Structure signals"
      help={(
        <Toggletip variant="how-to" label="Structure signals">
          <p>Extra signals this loop’s structure needs to be judged as a ratio, split range, override or feedforward. Without them the loop is judged on its own.</p>
        </Toggletip>
      )}>
      <div className="cpm-path-list">
        {signals.map(s => {
          const role = s.registryRole;
          const value = form.memberSignals?.[role] ?? '';
          const derived = deriveSignalPath(loc, form.loopId, role.toLowerCase());
          const label = memberSignalWord(role);
          const needed = neededWord(s.required);
          return (
            <SignalPathField key={role} id={`cpm-wizard-member-${role.toLowerCase()}`} label={label} value={value} placeholder="Not mapped"
              check={checks[role] ?? { error: null, warning: null }} onChange={e => setSignal(role, e.target.value)}>
              {value.trim() === '' && derived && (
                <button type="button" className="cpm-pill cpm-pill--muted cpm-path-field__add" title={derived} onClick={() => setSignal(role, derived)}>
                  + add as {shortPath(derived, loc)}
                </button>
              )}
              <span className="lt-sub lt-fieldlabel">
                {needed}
                <Toggletip variant="how-to" label={label}><p>{MEMBER_SIGNAL_HELP[role]}</p>{s.unit && <p>Unit: {s.unit}.</p>}</Toggletip>
              </span>
            </SignalPathField>
          );
        })}
      </div>
    </Part>
  );
};

export default StructureSignalsPart;
