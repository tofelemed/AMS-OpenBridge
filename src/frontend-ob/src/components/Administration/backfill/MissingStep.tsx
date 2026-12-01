'use client';

/**
 * CHG-251, step 2 · What's missing (the owner-approved sample backfill-tab-proposal.html): the totals first on one line (loops
 * checked · hours · slots missing · samples on the plant history), then each loop with its hours in the row hint, then the loops
 * that cannot be loaded. "← Back" keeps the inputs; Start is off when no loop can be loaded (CHG-247).
 */
import React from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { BackfillPreviewTable, previewTotals } from './BackfillPreviewTable';
import type { BackfillFlow } from './useBackfillFlow';
import { StepFoot, count } from './stepParts';

export const MissingStep: React.FC<{ flow: BackfillFlow }> = ({ flow }) => {
  const preview = flow.shown;
  if (!preview) return null;
  const t = previewTotals(preview);
  return (
    <>
      {t.loops > 0 && (
        <p className="cpm-admin-total">
          <strong>{count(t.loops)}</strong>{t.loops === 1 ? ' loop' : ' loops'}{' · '}
          <strong>{count(t.hours)}</strong>{t.hours === 1 ? ' hour' : ' hours'}{' · '}
          <strong>{count(t.missing)}</strong>{t.missing === 1 ? ' slot missing' : ' slots missing'}{' · '}
          <strong>{count(t.onOt)}</strong>{t.onOt === 1 ? ' sample' : ' samples'} on the plant history
        </p>
      )}
      <BackfillPreviewTable preview={preview} />
      {flow.error && <p className="cpm-field__error" role="alert">{flow.error}</p>}
      <StepFoot start={<ObcButton variant="flat" onClick={flow.back}>{'← Back'}</ObcButton>}>
        <ObcButton variant="raised" disabled={!flow.loadable || flow.busy} onClick={() => void flow.start()}>Start</ObcButton>
      </StepFoot>
    </>
  );
};

export default MissingStep;
