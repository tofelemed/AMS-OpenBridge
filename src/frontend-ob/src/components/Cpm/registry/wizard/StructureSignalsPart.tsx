/**
 * CHG-383 (loop types Phase 6B round 2b): the structure signals on the Signals tab. Shown only for a loop that carries extra
 * signals for a ratio, split range, override or feedforward (its open structures, the Structure tab's draft, or a signal it
 * already has). Each is a UNS path like the paths above: empty by default ("Not mapped"), "+ add as …/<tag>.<role>" fills the
 * derived path. Saved with the loop as an optional tag.
 * CHG-451 (owner review 21 Dec 2026): rows of the one Signals table, after the main signals; what a signal is and when it is
 * needed is its label's hover text (the part title and its "?" went), its unit in the Range / unit column.
 */
import React from 'react';
import type { MemberSignalRole } from '../../../../api/cpm/structures';
import { MEMBER_SIGNAL_HELP, memberSignalWord } from '../../looptypes/structureTypeWords';
import { deriveSignalPath } from '../../plantLocation';
import { shortPath } from '../signalPath';
import { neededWord, type MemberSignalSpec } from './memberSignals';
import { SignalPathRow } from './SignalPathField';
import type { FieldCheck, WizardState } from './wizardForm';

export const StructureSignalRows: React.FC<{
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
    <>
      {signals.map(s => {
        const role = s.registryRole;
        const value = form.memberSignals?.[role] ?? '';
        const derived = deriveSignalPath(loc, form.loopId, role.toLowerCase());
        return (
          <SignalPathRow key={role} id={`cpm-wizard-member-${role.toLowerCase()}`} label={memberSignalWord(role)} value={value} placeholder="Not mapped"
            hint={`${neededWord(s.required)} ${MEMBER_SIGNAL_HELP[role]}`} check={checks[role] ?? { error: null, warning: null }}
            onChange={e => setSignal(role, e.target.value)} range={s.unit ? <span className="cpm-reg-muted">{s.unit}</span> : null}>
            {value.trim() === '' && derived && (
              <button type="button" className="lt-link cpm-path-field__add" title={derived} onClick={() => setSignal(role, derived)}>
                + add as {shortPath(derived, loc)}
              </button>
            )}
          </SignalPathRow>
        );
      })}
    </>
  );
};

export default StructureSignalRows;
