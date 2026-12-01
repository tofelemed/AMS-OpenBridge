'use client';

/**
 * CHG-251, step 3 · Result (the owner-approved sample backfill-tab-proposal.html). While the run moves: its state in plain words
 * with the counts so far ("Loading · 41 of 58 loops · 67,540 samples loaded"; none while Waiting; the loops only when the run
 * carries both counts, CHG-252), refreshed every 5 s, and Cancel while it can still be stopped (until loaded: the backend refuses later). At the end
 * one line, "Done: 548 samples loaded, 98 results recalculated, 3 days updated" (plus the server's Done note, raw text on hover)
 * or "Failed: <server text>", and New backfill. A status that cannot be read says so with Retry.
 */
import React from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { STATE_WORDS, doneNote, type BackfillRun } from './backfillApi';
import type { BackfillFlow } from './useBackfillFlow';
import { StepFoot, count, plural } from './stepParts';

const Head: React.FC<{ glyph: string; children: React.ReactNode }> = ({ glyph, children }) => (
  <strong><span aria-hidden="true">{`${glyph} `}</span>{children}</strong>
);

/** Loading has started: the run is past Waiting, or a resumed run already holds loops (review M-4). */
const started = (run: BackfillRun) => run.state !== 'QUEUED' || (run.loopsDone ?? 0) > 0;

/** "41 of 58 loops · 67,540 samples loaded" once loading has started, each part only when the run carries it. */
const soFar = (run: BackfillRun) => (!started(run) ? '' : [
  run.loopsTotal != null && run.loopsDone != null ? `${count(run.loopsDone)} of ${plural(run.loopsTotal, 'loop', 'loops')}` : null,
  run.publishedCount != null ? `${plural(run.publishedCount, 'sample', 'samples')} loaded` : null,
].filter(Boolean).map(part => ` · ${part}`).join(''));

const doneLine = (run: BackfillRun) => [
  `${plural(run.publishedCount ?? 0, 'sample', 'samples')} loaded`,
  ...(run.resultsUpdated != null
    ? [`${plural(run.resultsUpdated, 'result', 'results')} recalculated`, `${plural(run.daysUpdated ?? 0, 'day', 'days')} updated`]
    : []),
].join(', ');

const RunLine: React.FC<{ run: BackfillRun }> = ({ run }) => {
  if (run.state === 'DONE') {
    return <p className="cpm-admin-result cpm-admin-result--ok" role="status"><Head glyph="✓">Done:</Head> {doneLine(run)}</p>;
  }
  if (run.state === 'FAILED') {
    return <p className="cpm-admin-result cpm-admin-result--bad" role="alert"><Head glyph="✕">Failed:</Head> {run.error?.trim() || 'The backfill did not finish'}</p>;
  }
  const off = run.state === 'CANCELLED';
  return (
    <p className={`cpm-admin-result ${off ? 'cpm-admin-result--off' : 'cpm-admin-result--run'}`} role="status">
      <Head glyph={off ? '○' : '◔'}>{STATE_WORDS[run.state]}</Head>{soFar(run)}
    </p>
  );
};

export const ResultStep: React.FC<{ flow: BackfillFlow }> = ({ flow }) => {
  const { run } = flow;
  const note = run?.state === 'DONE' ? doneNote(run.error) : null;
  return (
    <>
      {run && <RunLine run={run} />}
      {note && <p className="cpm-admin-note" title={run?.error ?? undefined}>{note}</p>}
      {flow.statusLost && <p className="cpm-field__error" role="alert">Could not read the backfill status</p>}
      {flow.error && <p className="cpm-field__error" role="alert">{flow.error}</p>}
      <StepFoot>
        {flow.statusLost && <ObcButton variant="normal" onClick={flow.retryStatus}>Retry</ObcButton>}
        {flow.cancellable
          ? <ObcButton variant="normal" disabled={flow.busy} onClick={() => void flow.cancel()}>Cancel</ObcButton>
          : <ObcButton variant="raised" disabled={flow.active} onClick={flow.newBackfill}>New backfill</ObcButton>}
      </StepFoot>
    </>
  );
};

export default ResultStep;
