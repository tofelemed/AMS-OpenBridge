'use client';

/**
 * CHG-435 (loop types R02 SME fixes, D10 / M5): Normal mode required, the centred dialog behind the loop form's Change. When the
 * loop must be in its normal mode: Not set, Always, or Always except in approved modes (chosen as boxes, at least one). Saved at
 * once (cplm-api PUT required-duty, cpm.manage), like a structure's Change in the same tab; a refusal stays in the dialog. The
 * layout is the registry dialogs': the field grid, the label with its ?, Cancel then the primary button.
 */
import React, { useId, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { Dialog } from '../../../../ui/Dialog';
import { Toggletip } from '../../../../ui/Toggletip';
import { DUTY_MODES, type RequiredDuty } from '../../../../api/cpm/looptypeSettings';
import { useSetRequiredDuty } from '../../../../hooks/useLoopTypeSettings';
import { reasonOf } from '../../ActionReceipt';
import ReasonedButton from '../../ReasonedButton';
import { DUTY_CHOICES, dutyDraftOf, dutyModeWord, dutyProblem, dutyRequestOf, type DutyDraft } from './requiredDuty';

export const DUTY_HELP = 'When the loop must be in its normal mode. Not set: the time in each mode is shown, without a judgement.';

export const RequiredDutyDialog: React.FC<{
  loopId: string;
  subtitle?: string;
  duty: RequiredDuty | null | undefined;
  onClose: () => void;
  onDone?: (d: RequiredDuty) => void;
}> = ({ loopId, subtitle, duty, onClose, onDone }) => {
  const id = useId();
  const save = useSetRequiredDuty();
  const [draft, setDraft] = useState<DutyDraft>(() => dutyDraftOf(duty));
  const [error, setError] = useState<string | null>(null);
  const problem = dutyProblem(draft);
  const toggle = (m: string, on: boolean) => setDraft(d => ({ ...d, modes: on ? [...d.modes, m] : d.modes.filter(x => x !== m) }));
  const go = () => {
    setError(null);
    save.mutate({ loopId, req: dutyRequestOf(draft) }, {
      onSuccess: v => { onDone?.(v); onClose(); },
      onError: e => setError(reasonOf(e)),
    });
  };
  return (
    <Dialog open onClose={() => { if (!save.isPending) onClose(); }} title="Normal mode required" subtitle={subtitle ?? loopId}
      footer={(
        <>
          <ObcButton variant="normal" disabled={save.isPending} onClick={onClose}>Cancel</ObcButton>
          <ReasonedButton variant="raised" disabled={save.isPending || !!problem} reason={problem} onClick={go}>
            {save.isPending ? 'Saving…' : 'Save'}
          </ReasonedButton>
        </>
      )}>
      <div className="cpm-reg-form-grid cpm-reg-form-grid--two">
        <div className="cpm-field cpm-reg-field">
          <span className="cpm-title-row">
            <label className="ui-field__label" htmlFor={`${id}-kind`}>Required</label>
            <Toggletip variant="how-to" label="Required"><p>{DUTY_HELP}</p></Toggletip>
          </span>
          <select id={`${id}-kind`} className="cpm-select" value={draft.kind}
            onChange={e => setDraft(d => ({ ...d, kind: e.target.value as DutyDraft['kind'] }))}>
            {DUTY_CHOICES.map(([v, t]) => <option key={v || 'none'} value={v}>{t}</option>)}
          </select>
        </div>
      </div>
      {draft.kind === 'EXCEPT_MODES' && (
        <fieldset className="cpm-field lt-fieldset">
          <legend className="cpm-title-row">
            <span className="ui-field__label">Approved modes</span>
            <Toggletip variant="how-to" label="Approved modes"><p>Time in these modes is not counted against the loop, for example an approved start-up in Automatic.</p></Toggletip>
          </legend>
          <div className="cpm-reg-form-grid">
            {DUTY_MODES.map(m => (
              <label key={m} className="cpm-check cpm-reg-check">
                <input type="checkbox" checked={draft.modes.includes(m)} onChange={e => toggle(m, e.target.checked)} />
                <span>{dutyModeWord(m)}</span>
              </label>
            ))}
          </div>
        </fieldset>
      )}
      {error && <p className="cpm-field__error" role="alert">{error}</p>}
    </Dialog>
  );
};

export default RequiredDutyDialog;
