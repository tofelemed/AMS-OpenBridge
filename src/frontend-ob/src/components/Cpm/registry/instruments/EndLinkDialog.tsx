'use client';

/**
 * CHG-327 / CHG-329 (loop types Phase 6A; owner change of 18 Dec to decision 10: short actions in centred dialogs): End link for
 * a device, from its own page or from the loop form's Signals. The day it stopped (not in the future, not before it started)
 * and an optional note; the link's history stays. Administrators only (owner Q5); a refusal stays in the dialog.
 */
import React, { useId, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { Dialog } from '../../../../ui/Dialog';
import { Button } from '../../../../ui/Button';
import type { InstrumentLink } from '../../../../api/cpm/instruments';
import { useEndLink } from '../../../../hooks/useLoopTypes';
import { reasonOf } from '../../ActionReceipt';
import { REASON_LIMIT } from '../RetireLoopDialog';
import { dayToSend, todayInput } from '../looptypes/ltTime';

export const EndLinkDialog: React.FC<{
  link: Pick<InstrumentLink, 'linkId' | 'loopId' | 'signalRole' | 'validFrom'>;
  tag: string;
  onClose: () => void;
  onDone?: () => void;
}> = ({ link, tag, onClose, onDone }) => {
  const id = useId();
  const end = useEndLink();
  const [day, setDay] = useState(todayInput());
  const [note, setNote] = useState('');
  const [error, setError] = useState<string | null>(null);
  const go = () => {
    setError(null);
    end.mutate({ linkId: link.linkId, validTo: dayToSend(day), note: note.trim() || null }, {
      onSuccess: () => { onDone?.(); onClose(); },
      onError: e => setError(reasonOf(e)),
    });
  };
  return (
    <Dialog open onClose={() => { if (!end.isPending) onClose(); }} title="End link"
      subtitle={`${tag} · ${link.loopId} ${link.signalRole}`}
      description="From that day the device is no longer linked to this signal. The history stays."
      footer={(
        <>
          <ObcButton variant="normal" disabled={end.isPending} onClick={onClose}>Cancel</ObcButton>
          <Button variant="destructive" disabled={end.isPending} onClick={go}>{end.isPending ? 'Ending…' : 'End link'}</Button>
        </>
      )}>
      <div className="cpm-reg-form-grid">
        <label className="cpm-field cpm-reg-field">
          <span className="ui-field__label">End on</span>
          <input className="cpm-input" type="date" value={day} max={todayInput()} min={link.validFrom.slice(0, 10)} onChange={e => setDay(e.target.value)} />
        </label>
      </div>
      <div className="cpm-field">
        <label className="ui-field__label" htmlFor={id}>Note</label>
        <textarea id={id} className="cpm-textarea" rows={2} maxLength={REASON_LIMIT} value={note} onChange={e => setNote(e.target.value)} />
        {error && <p className="cpm-field__error" role="alert">{error}</p>}
      </div>
    </Dialog>
  );
};

export default EndLinkDialog;
