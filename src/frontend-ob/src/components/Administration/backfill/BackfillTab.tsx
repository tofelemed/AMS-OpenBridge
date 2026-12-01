'use client';

/**
 * Administration › Backfill (CHG-251, owner request 1 Dec 2026 and the approved sample docs/theme/redesign/samples/
 * backfill-tab-proposal.html; design docs/superpowers/specs/2026-12-01-backfill-tab-design.md). Loading from the plant's history
 * step by step on the tab page: Range → What's missing → Result, with the step tabs and button order of Add data source
 * (CHG-172), no "Step n of 3". It replaced the Backfill dialog on a data source's detail. With no plant history source the tab
 * holds one line and no steps (turn it on when it is off, else add one). The state and the rules are in useBackfillFlow.
 */
import React from 'react';
import { Tabs, tabPanelProps } from '../../../ui/Tabs';
import { errorText } from './backfillApi';
import { MissingStep } from './MissingStep';
import { RangeStep } from './RangeStep';
import { ResultStep } from './ResultStep';
import { useBackfillFlow, type Step } from './useBackfillFlow';

const ID = 'admin-backfill';
const STEPS: ReadonlyArray<{ value: Step; label: string }> = [
  { value: 'range', label: 'Range' },
  { value: 'missing', label: "What's missing" },
  { value: 'result', label: 'Result' },
];

export const BackfillTab: React.FC = () => {
  const flow = useBackfillFlow();
  const { view } = flow;

  if (flow.sourcesLoading) return <div className="cpm-admin-loading"><div className="spinner" /></div>;
  if (flow.sourcesError || flow.sources.length === 0) {
    return (
      <section className="cpm-surface cpm-admin-steps" aria-label="Backfill">
        {flow.sourcesError
          ? <p className="cpm-field__error" role="alert">{errorText(flow.sourcesError)}</p>
          : <p className="cpm-admin-none">{flow.sourceOff ? 'Turn on the plant history source in Data sources.' : 'Add a plant history source in Data sources.'}</p>}
      </section>
    );
  }

  /** Result opens once there is a run; What's missing waits for a Check of what is typed; Range stays open during a run (owner, 1 Dec). */
  const off = (s: Step) => (s === 'result' ? !flow.hasRun : s === 'missing' && !flow.shown);
  return (
    <section className="cpm-surface cpm-admin-steps" aria-label="Backfill">
      <Tabs idBase={ID} label="Backfill" value={view} options={STEPS.map(s => ({ ...s, disabled: off(s.value) }))} onChange={flow.goTo} />
      <div {...tabPanelProps(ID, view)}>
        {view === 'range' && <RangeStep flow={flow} />}
        {view === 'missing' && <MissingStep flow={flow} />}
        {view === 'result' && <ResultStep flow={flow} />}
      </div>
    </section>
  );
};

export default BackfillTab;
