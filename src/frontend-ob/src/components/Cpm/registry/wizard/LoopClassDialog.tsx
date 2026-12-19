'use client';

/**
 * CHG-428 (loop types R02, SME review 13 / 18): Loop class, the centred dialog behind the loop form's Change, built as the Normal
 * mode required dialog (CHG-435): the field grid with Measurement and Operation, each label with its ?, Cancel then Save. Saved
 * at once (cplm-api PUT loop-class, cpm.manage); a refusal stays in the dialog.
 */
import React, { useId, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { Dialog } from '../../../../ui/Dialog';
import { Toggletip } from '../../../../ui/Toggletip';
import { MEASUREMENT_KINDS, OPERATION_CLASSES, type LoopClass } from '../../../../api/cpm/looptypeSettings';
import { useSetLoopClass } from '../../../../hooks/useLoopTypeSettings';
import { reasonOf } from '../../ActionReceipt';
import ReasonedButton from '../../ReasonedButton';
import {
  classDraftOf, classRequestOf, MEASUREMENT_HELP, MEASUREMENT_WORD, OPERATION_HELP, OPERATION_WORD, type ClassDraft,
} from './loopClass';

export const LoopClassDialog: React.FC<{
  loopId: string;
  subtitle?: string;
  loopClass: LoopClass | null | undefined;
  onClose: () => void;
  onDone?: (c: LoopClass) => void;
}> = ({ loopId, subtitle, loopClass, onClose, onDone }) => {
  const id = useId();
  const save = useSetLoopClass();
  const [draft, setDraft] = useState<ClassDraft>(() => classDraftOf(loopClass));
  const [error, setError] = useState<string | null>(null);
  const go = () => {
    setError(null);
    save.mutate({ loopId, req: classRequestOf(draft) }, {
      onSuccess: v => { onDone?.(v); onClose(); },
      onError: e => setError(reasonOf(e)),
    });
  };
  const choice = (key: keyof ClassDraft, label: string, help: string, values: readonly string[], words: Record<string, string>) => (
    <div className="cpm-field cpm-reg-field">
      <span className="cpm-title-row">
        <label className="ui-field__label" htmlFor={`${id}-${key}`}>{label}</label>
        <Toggletip variant="how-to" label={label}><p>{help}</p></Toggletip>
      </span>
      <select id={`${id}-${key}`} className="cpm-select" value={draft[key]} onChange={e => setDraft(d => ({ ...d, [key]: e.target.value }))}>
        {values.map(v => <option key={v} value={v}>{words[v]}</option>)}
      </select>
    </div>
  );
  return (
    <Dialog open onClose={() => { if (!save.isPending) onClose(); }} title="Loop class" subtitle={subtitle ?? loopId}
      footer={(
        <>
          <ObcButton variant="normal" disabled={save.isPending} onClick={onClose}>Cancel</ObcButton>
          <ReasonedButton variant="raised" disabled={save.isPending} onClick={go}>
            {save.isPending ? 'Saving…' : 'Save'}
          </ReasonedButton>
        </>
      )}>
      <div className="cpm-reg-form-grid">
        {choice('measurementKind', 'Measurement', MEASUREMENT_HELP, MEASUREMENT_KINDS, MEASUREMENT_WORD)}
        {choice('operationClass', 'Operation', OPERATION_HELP, OPERATION_CLASSES, OPERATION_WORD)}
      </div>
      {error && <p className="cpm-field__error" role="alert">{error}</p>}
    </Dialog>
  );
};

export default LoopClassDialog;
