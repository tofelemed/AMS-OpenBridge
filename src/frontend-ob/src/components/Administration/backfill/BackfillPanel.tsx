'use client';

/**
 * Backfill from the plant's history (CHG-234): From, To and Loops, Check shows what is missing, Start loads it, Cancel stops it.
 * Start stays off until a check has run for exactly what is typed (any edit clears the check). While a run is active its state
 * word refreshes every 5 s; one run at a time, so a 409 reads "Another backfill is running". Times are UTC (tooltip).
 * Final review B: Cancel only while the run is waiting, loading or checking (later the backend refuses it); a DONE run's note
 * ("Too old to recalculate") is one plain line with the raw text on hover; a failure reason is one tooltip.
 */
import React, { useId, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { Dialog } from '../../../ui/Dialog';
import { Toggletip } from '../../../ui/Toggletip';
import { Field, Grid, Part } from '../../Cpm/registry/wizard/editorParts';
import { TonePill } from '../../Cpm/shared';
import { extractApiError } from '../dataSourcesApi';
import {
  STATE_WORDS, cancelBackfill, doneNote, isActiveState, isCancellableState, isConflict, previewBackfill, startBackfill,
  type PreviewResponse,
} from './backfillApi';
import { BackfillPreviewTable } from './BackfillPreviewTable';
import { useBackfillRun } from './useBackfillRun';

const help = (label: string, text: string) => <Toggletip variant="how-to" label={label}><p>{text}</p></Toggletip>;
const parseLoops = (text: string) => [...new Set(text.split(/[\s,;]+/).filter(Boolean))];
const utc = (local: string) => (!local ? '' : `${local}${local.length === 16 ? ':00' : ''}Z`);

export const BackfillPanel: React.FC<{ dataSourceId: string; sourceName?: string; onClose: () => void }> = ({ dataSourceId, sourceName, onClose }) => {
  const id = useId();
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const [loops, setLoops] = useState('');
  const [preview, setPreview] = useState<PreviewResponse | null>(null);
  const [runId, setRunId] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const query = useBackfillRun(runId);
  const run = query.data;
  const statusLost = query.isError && !run;

  const active = isActiveState(run?.state) || (!!runId && !run && !statusLost);
  const note = run?.state === 'DONE' ? doneNote(run.error) : null;
  const request = () => ({ dataSourceId, loopIds: parseLoops(loops), fromUtc: utc(from), toUtc: utc(to) });
  const filled = !!from && !!to && parseLoops(loops).length > 0;
  const edit = (set: (v: string) => void) => (e: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => {
    set(e.target.value);
    setPreview(null);
    setError(null);
  };

  const guard = async (fn: () => Promise<void>) => {
    setBusy(true);
    setError(null);
    try { await fn(); } catch (err) { setError(isConflict(err) ? 'Another backfill is running' : extractApiError(err).message); } finally { setBusy(false); }
  };
  const check = () => guard(async () => setPreview(await previewBackfill(request())));
  const start = () => guard(async () => { setRunId((await startBackfill(request())).backfillId); setPreview(null); });
  const cancel = () => guard(async () => { await cancelBackfill(runId as string); await query.refetch(); });

  const footer = (
    <>
      <ObcButton variant="flat" onClick={onClose}>Close</ObcButton>
      {statusLost && <ObcButton variant="normal" onClick={() => void query.refetch()}>Retry</ObcButton>}
      {isCancellableState(run?.state) && <ObcButton variant="normal" disabled={busy} onClick={() => void cancel()}>Cancel</ObcButton>}
      <ObcButton variant="normal" disabled={!filled || busy || active} onClick={() => void check()}>Check</ObcButton>
      <ObcButton variant="raised" disabled={!preview || busy || active} onClick={() => void start()}>Start</ObcButton>
    </>
  );

  return (
    <Dialog open size="wide" title="Backfill" subtitle={sourceName} onClose={onClose} footer={footer}>
      <Part title="Range" help={help('Range', 'Times are UTC. The end must be at least 10 minutes in the past. Samples already here are skipped.')}>
        <Grid>
          <Field id={`${id}-f`} label="From">
            <input id={`${id}-f`} type="datetime-local" className="cpm-input" value={from} onChange={edit(setFrom)} />
          </Field>
          <Field id={`${id}-t`} label="To">
            <input id={`${id}-t`} type="datetime-local" className="cpm-input" value={to} onChange={edit(setTo)} />
          </Field>
        </Grid>
        <Field id={`${id}-l`} label="Loops" help={help('Loops', 'Loop tags, separated by commas, spaces or new lines.')}>
          <textarea id={`${id}-l`} className="cpm-textarea" rows={3} value={loops} onChange={edit(setLoops)} />
        </Field>
      </Part>
      {preview && <BackfillPreviewTable preview={preview} />}
      {run && (
        <p role="status" className="cpm-admin-inline">
          <TonePill tone={run.state === 'FAILED' ? 'bad' : run.state === 'DONE' ? 'good' : 'muted'}>{STATE_WORDS[run.state]}</TonePill>
          {run.state === 'FAILED' && <span title={run.error ?? undefined}>The backfill did not finish</span>}
          {run.state === 'DONE' && <span>{`${run.publishedCount ?? 0} samples loaded`}</span>}
          {run.state === 'DONE' && run.resultsUpdated != null && <span>{`${run.resultsUpdated} results updated · ${run.daysUpdated ?? 0} days updated`}</span>}
          {note && <span title={run.error ?? undefined}>{note}</span>}
        </p>
      )}
      {statusLost && <p className="cpm-field__error" role="alert">Could not read the backfill status</p>}
      {error && <p className="cpm-field__error" role="alert">{error}</p>}
    </Dialog>
  );
};

export default BackfillPanel;
