'use client';

/**
 * CHG-251, step 1 · Range (the owner-approved sample backfill-tab-proposal.html): the plant history source (its name, or a select
 * when there are several), From and To in plant time with the zone in the label, Loops typed or the All loops tick box (the
 * OpenBridge checkbox item, so its text ticks it too). Cancel clears the inputs; "Next: What's missing →" runs the Check, and a
 * problem keeps the user here and says why (as in Add data source).
 */
import React, { useId } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { ObcCheckboxItem, type ObcCheckboxChangeEvent } from '@oicl/openbridge-webcomponents-react/components/checkbox-item/checkbox-item';
import { Field, Grid } from '../../Cpm/registry/wizard/editorParts';
import { zoneTag } from '../adminTime';
import type { BackfillFlow } from './useBackfillFlow';
import { StepFoot, help } from './stepParts';

type BoxStatus = ObcCheckboxChangeEvent['detail']['status'];
/** The wrapper types `status` as an enum the React package does not export; the values are these words. */
const boxStatus = (on: boolean) => (on ? 'checked' : 'unchecked') as unknown as BoxStatus;

export const RangeStep: React.FC<{ flow: BackfillFlow }> = ({ flow }) => {
  const id = useId();
  const zone = zoneTag();
  const typed = (set: (v: string) => void) => (e: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement | HTMLSelectElement>) => set(e.target.value);
  const shownError = flow.error ?? flow.problem;
  return (
    <>
      <div className="cpm-admin-steps__fields">
        {flow.sources.length > 1 ? (
          <Field id={`${id}-s`} label="Source">
            <select id={`${id}-s`} className="cpm-select" value={flow.source?.configId} onChange={typed(flow.setSource)}>
              {flow.sources.map(s => <option key={s.configId} value={s.configId}>{s.name}</option>)}
            </select>
          </Field>
        ) : (
          <div className="cpm-field cpm-reg-field">
            <span className="ui-field__label">Source</span>
            <span className="cpm-admin-ro">{flow.source?.name}</span>
          </div>
        )}
        <Grid>
          <Field id={`${id}-f`} label={`From · ${zone}`}>
            <input id={`${id}-f`} type="datetime-local" className="cpm-input" value={flow.from} onChange={typed(flow.setFrom)} />
          </Field>
          <Field id={`${id}-t`} label={`To · ${zone}`} help={help('To', 'The end must be at least 10 minutes in the past. Samples already here are skipped.')}>
            <input id={`${id}-t`} type="datetime-local" className="cpm-input" value={flow.to} onChange={typed(flow.setTo)} />
          </Field>
        </Grid>
        <Field id={`${id}-l`} label="Loops"
          help={<>
            {help('Loops', 'Loop tags, separated by commas, spaces or new lines.')}
            <ObcCheckboxItem status={boxStatus(flow.allLoops)} label="All loops"
              onChange={(e: ObcCheckboxChangeEvent) => flow.setAllLoops(String(e.detail.status) === 'checked')} />
          </>}
          note={flow.typedAll && <p id={`${id}-n`} className="cpm-field__error">Tick All loops instead</p>}>
          <textarea id={`${id}-l`} className="cpm-textarea" rows={3} value={flow.loops} onChange={typed(flow.setLoops)} disabled={flow.allLoops}
            aria-invalid={flow.typedAll || undefined} aria-describedby={flow.typedAll ? `${id}-n` : undefined} />
        </Field>
      </div>
      {shownError && <p className="cpm-field__error" role="alert">{shownError}</p>}
      <StepFoot start={<ObcButton variant="flat" onClick={flow.reset}>Cancel</ObcButton>}>
        <ObcButton variant="raised" disabled={flow.busy} onClick={flow.next}>{"Next: What's missing →"}</ObcButton>
      </StepFoot>
    </>
  );
};

export default RangeStep;
