'use client';

/**
 * CHG-319 (loop types Phase 6A, owner-approved sample loop-types-structures.html): End structure and Reject, each with a
 * required reason (the reason dialog of Retire loop: a disabled button says "Write a reason first"; a refusal stays in the
 * dialog with the typed reason). End takes the day it stopped (not in the future); from then its loops count as single loops
 * again and the history stays. Owner Q6: an Engineer may end a confirmed structure alone (cplm-api allows it, RetireAsync).
 */
import React, { useId, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { Dialog } from '../../../../ui/Dialog';
import { Button } from '../../../../ui/Button';
import type { ControlStructure } from '../../../../api/cpm/structures';
import { useDecideStructure, useRetireStructure } from '../../../../hooks/useLoopTypes';
import { reasonOf } from '../../ActionReceipt';
import { REASON_LIMIT } from '../RetireLoopDialog';
import { dayToSend, todayInput } from '../looptypes/ltTime';
import { kindWord, structureTitle } from './structureWords';

export const StructureReasonDialog: React.FC<{
  structure: ControlStructure;
  mode: 'end' | 'reject';
  onClose: () => void;
  onDone: (s: ControlStructure) => void;
}> = ({ structure, mode, onClose, onDone }) => {
  const id = useId();
  const retire = useRetireStructure();
  const decide = useDecideStructure();
  const [reason, setReason] = useState('');
  const [day, setDay] = useState(todayInput());
  const [error, setError] = useState<string | null>(null);
  const end = mode === 'end';
  const pending = retire.isPending || decide.isPending;
  const trimmed = reason.trim();
  const callbacks = { onSuccess: (r: { structure: ControlStructure }) => onDone(r.structure), onError: (e: unknown) => setError(reasonOf(e)) };
  const go = () => {
    setError(null);
    if (end) retire.mutate({ id: structure.structureId, validTo: dayToSend(day), note: trimmed }, callbacks);
    else decide.mutate({ id: structure.structureId, decision: 'reject', note: trimmed }, callbacks);
  };
  const label = end ? 'End structure' : 'Reject';
  return (
    <Dialog open onClose={() => { if (!pending) onClose(); }} title={label}
      subtitle={`${kindWord(structure.kind)} · ${structureTitle(structure)}`}
      description={end ? 'From that day the loops count as single loops again. The history stays.' : 'The proposal is closed and the loops stay as they are.'}
      footer={(
        <>
          <ObcButton variant="normal" disabled={pending} onClick={onClose}>Cancel</ObcButton>
          <Button variant="destructive" disabled={pending || trimmed === ''} reason={trimmed === '' ? 'Write a reason first' : undefined} onClick={go}>{label}</Button>
        </>
      )}>
      {end && structure.status === 'CONFIRMED' && (
        <div className="cpm-reg-form-grid">
          <label className="cpm-field cpm-reg-field">
            <span className="ui-field__label">End on</span>
            <input className="cpm-input" type="date" value={day} max={todayInput()} min={structure.validFrom.slice(0, 10)}
              onChange={e => setDay(e.target.value)} />
          </label>
        </div>
      )}
      <div className="cpm-field lt-part">
        <label className="ui-field__label" htmlFor={id}>Reason (required)</label>
        <textarea id={id} className="cpm-textarea" rows={3} maxLength={REASON_LIMIT} value={reason} onChange={e => setReason(e.target.value)} />
        {error && <p className="cpm-field__error" role="alert">{error}</p>}
      </div>
    </Dialog>
  );
};

export default StructureReasonDialog;
