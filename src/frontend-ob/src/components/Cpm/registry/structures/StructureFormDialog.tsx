'use client';

/**
 * CHG-319 (loop types Phase 6A, owner-approved sample loop-types-structures.html): Add structure and Change. An Administrator
 * saves (a cascade is confirmed at once); an Engineer sends it for confirmation by a second person. Change on a proposal
 * replaces it; Change on a confirmed structure ends it on the new start day and saves the new one (cplm-api changes only a
 * proposal: "end it and propose a new one"), so the history keeps both. A refusal stays in the dialog with its plain sentence.
 * CHG-381 (loop types Phase 6B round 2b): the readiness of a ratio, split range, override or feedforward under the fields; an
 * Administrator's not-ready structure is saved to wait ("Save as waiting", the first missing item beside the button).
 * CHG-452 (UI cleanup Phase 4): no subtitle (the page title is behind it), no "A second person confirms it" (the button says
 * it), no note under the fields: a confirmed structure's Change names its date "New start".
 */
import React, { useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { Dialog } from '../../../../ui/Dialog';
import type { CpmLoop } from '../../../../api/cpmApi';
import type { ControlStructure } from '../../../../api/cpm/structures';
import { useCreateStructure, useEditStructure, useRetireStructure } from '../../../../hooks/useLoopTypes';
import { reasonOf } from '../../ActionReceipt';
import ReasonedButton from '../../ReasonedButton';
import { dayToSend } from '../looptypes/ltTime';
import { draftOf, draftProblem, emptyDraft, requestOf, type StructureDraft } from './structureDraft';
import { StructureFields } from './StructureFields';
import { ReadinessList } from './ReadinessList';
import { useDraftReadinessOf } from './useDraftReadinessOf';
import { notReadyText } from './structureWords';

export const StructureFormDialog: React.FC<{
  loops: CpmLoop[];
  /** Admin / SuperAdmin: saved (a cascade confirmed at once); otherwise sent for confirmation. */
  elevated: boolean;
  /** Change this structure; absent = Add. */
  change?: ControlStructure;
  onClose: () => void;
  onDone: (s: ControlStructure, message?: string | null) => void;
}> = ({ loops, elevated, change, onClose, onDone }) => {
  const create = useCreateStructure();
  const edit = useEditStructure();
  const retire = useRetireStructure();
  const [draft, setDraft] = useState<StructureDraft>(() => (change && draftOf(change)) || emptyDraft());
  const [error, setError] = useState<string | null>(null);
  const pending = create.isPending || edit.isPending || retire.isPending;
  const problem = draftProblem(draft);
  // CHG-381 (Phase 5): an Administrator's structure is confirmed on save when it is ready (a cascade always is); one that is
  // not ready is saved to wait, with what is missing. An Engineer's always waits for a second person.
  const ready = useDraftReadinessOf(draft);
  const saves = elevated && !ready.notReady;
  const waitWhy = elevated && ready.notReady ? notReadyText(ready.readiness) : null;

  const save = async () => {
    setError(null);
    const req = requestOf(draft);
    try {
      if (change?.status === 'PROPOSED') {
        const r = await edit.mutateAsync({ id: change.structureId, req });
        onDone(r.structure, r.message);
        return;
      }
      if (change?.status === 'CONFIRMED') {
        await retire.mutateAsync({ id: change.structureId, validTo: dayToSend(draft.day), note: draft.note.trim() || 'Changed' });
        try {
          const r = await create.mutateAsync(req);
          onDone(r.structure, r.message);
        } catch (e) {
          setError(`The old structure ended, but the new one was not saved: ${reasonOf(e)}`);
        }
        return;
      }
      const r = await create.mutateAsync(req);
      onDone(r.structure, r.message);
    } catch (e) {
      setError(reasonOf(e));
    }
  };

  const title = change ? 'Change structure' : 'Add structure';
  return (
    <Dialog open size="wide" title={title} onClose={() => { if (!pending) onClose(); }}
      footer={(
        <>
          <ObcButton variant="normal" disabled={pending} onClick={onClose}>Cancel</ObcButton>
          <span className="cpm-reasoned">
            <ReasonedButton variant="raised" disabled={pending || !!problem} reason={problem} onClick={() => void save()}>
              {saves ? 'Save' : elevated ? 'Save as waiting' : 'Send for confirmation'}
            </ReasonedButton>
            {!saves && !problem && waitWhy && <span className="cpm-reasoned__why">{waitWhy}</span>}
          </span>
        </>
      )}>
      <StructureFields draft={draft} onChange={setDraft} loops={loops} dayLabel={change?.status === 'CONFIRMED' ? 'New start' : undefined} />
      <ReadinessList readiness={ready.readiness} loading={ready.loading} error={ready.error} />
      {error && <p className="cpm-field__error" role="alert">{error}</p>}
    </Dialog>
  );
};

export default StructureFormDialog;
