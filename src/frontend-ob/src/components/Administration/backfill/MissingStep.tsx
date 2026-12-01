'use client';

/**
 * CHG-251, step 2 · What's missing (the owner-approved sample backfill-tab-proposal.html): the totals first as grey OpenBridge
 * tags (owner, 1 Dec: one tag each, spaced; grey because colour is kept for alarm and state meaning): loops · hours · slots
 * missing · samples available. Then each loop with its hours in the row hint, then the loops
 * that cannot be loaded. "← Back" keeps the inputs and is off while Start is on its way (review M-9). Start is off when no loop
 * can be loaded (CHG-247) and while the user's own run still moves (owner, 1 Dec: the Check stays on during a run, Start stays off).
 */
import React from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { ObcTag } from '@oicl/openbridge-webcomponents-react/components/tag/tag';
import type { TagColor } from '@oicl/openbridge-webcomponents/dist/components/tag/tag.js';
import { BackfillPreviewTable, previewTotals } from './BackfillPreviewTable';
import type { BackfillFlow } from './useBackfillFlow';
import { StepFoot, plural } from './stepParts';

/** OpenBridge's neutral tag colour (TagColor.gray); a type-only import keeps the core module out of this file's runtime. */
const GRAY = 'gray' as TagColor;

export const MissingStep: React.FC<{ flow: BackfillFlow }> = ({ flow }) => {
  const preview = flow.shown;
  if (!preview) return null;
  const t = previewTotals(preview);
  return (
    <>
      {t.loops > 0 && (
        <ul className="cpm-admin-totals" aria-label="Totals">
          {[
            plural(t.loops, 'loop', 'loops'),
            plural(t.hours, 'hour', 'hours'),
            plural(t.missing, 'slot missing', 'slots missing'),
            `${plural(t.onOt, 'sample', 'samples')} available`,
          ].map(label => <li key={label}><ObcTag label={label} color={GRAY} /></li>)}
        </ul>
      )}
      <BackfillPreviewTable preview={preview} />
      {flow.error && <p className="cpm-field__error" role="alert">{flow.error}</p>}
      <StepFoot start={<ObcButton variant="flat" disabled={flow.busy} onClick={flow.back}>{'← Back'}</ObcButton>}>
        <ObcButton variant="raised" disabled={!flow.canStart || flow.busy} onClick={() => void flow.start()}>Start</ObcButton>
      </StepFoot>
    </>
  );
};

export default MissingStep;
