'use client';

/**
 * CHG-251, step 2 · What's missing (the owner-approved sample backfill-tab-proposal.html): the totals first as grey OpenBridge
 * tags (owner, 1 Dec: one tag each, spaced; grey because colour is kept for alarm and state meaning): loops · hours · slots
 * missing · samples available. Then each loop with its hours in the row hint, then the loops
 * that cannot be loaded. "← Back" keeps the inputs; Start is off when no loop can be loaded (CHG-247).
 */
import React from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { ObcTag } from '@oicl/openbridge-webcomponents-react/components/tag/tag';
import type { TagColor } from '@oicl/openbridge-webcomponents/dist/components/tag/tag.js';

/** OpenBridge's neutral tag colour (TagColor.gray); a type-only import keeps the core module out of this file's runtime. */
const GRAY = 'gray' as TagColor;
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
        <ul className="cpm-admin-totals" aria-label="Totals">
          {[
            `${count(t.loops)} ${t.loops === 1 ? 'loop' : 'loops'}`,
            `${count(t.hours)} ${t.hours === 1 ? 'hour' : 'hours'}`,
            `${count(t.missing)} ${t.missing === 1 ? 'slot missing' : 'slots missing'}`,
            `${count(t.onOt)} ${t.onOt === 1 ? 'sample' : 'samples'} available`,
          ].map(label => <li key={label}><ObcTag label={label} color={GRAY} /></li>)}
        </ul>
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
