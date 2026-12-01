'use client';

/**
 * Backfill from the plant's history (CHG-234): From, To and Loops, Check shows what is missing, Start loads it, Cancel stops it.
 * Start stays off until a check has run for exactly what is typed (any edit clears the check). While a run is active its state
 * word refreshes every 5 s; one run at a time. Final review B: Cancel only while the run is waiting, loading or checking (later
 * the backend refuses it); a DONE run's note ("Too old to recalculate") is one plain line with the raw text on hover; a failure
 * reason is one tooltip.
 * v2.10.2: CHG-245 an All loops tick box (owner-approved, the OpenBridge checkbox item, so its text ticks it too) sends
 * `allLoops: true` and no ids; a typed "all" is refused, never sent as ids. CHG-246 From and To are read in the plant zone, named
 * in their labels; every refusal shows the server's own words; the panel finds the user's own running run of this source again
 * (and shows it instead of a 409); Check stays on during a run (it only reads). CHG-247 Start stays off when no loop can be
 * loaded. Review I-2: a Check's answer is kept only while the fields still say what was checked (a late answer is dropped).
 */
import React, { useId, useRef, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { ObcCheckboxItem, type ObcCheckboxChangeEvent } from '@oicl/openbridge-webcomponents-react/components/checkbox-item/checkbox-item';
import { Dialog } from '../../../ui/Dialog';
import { Toggletip } from '../../../ui/Toggletip';
import { siteZone, zoneInputToIso } from '../../../cpa/siteTime';
import { useAuthStore } from '../../../store/authStore';
import { Field, Grid, Part } from '../../Cpm/registry/wizard/editorParts';
import { TonePill } from '../../Cpm/shared';
import { zoneTag } from '../adminTime';
import {
  STATE_WORDS, cancelBackfill, doneNote, errorText, isActiveState, isCancellableState, isConflict, ownActiveRun, previewBackfill,
  startBackfill, type PreviewRequest, type PreviewResponse,
} from './backfillApi';
import { BackfillPreviewTable } from './BackfillPreviewTable';
import { useBackfillRun, useBackfillRuns } from './useBackfillRun';

type BoxStatus = ObcCheckboxChangeEvent['detail']['status'];

const help = (label: string, text: string) => <Toggletip variant="how-to" label={label}><p>{text}</p></Toggletip>;
/** Loop tags as typed: commas, semicolons, spaces or new lines between them. */
const parseLoops = (text: string) => [...new Set(text.split(/[\s,;]+/).filter(Boolean))];
/** "all" among the typed tags ("All loops") is the tick box's job, never a loop id. */
const saysAll = (ids: string[]) => ids.some(t => t.toLowerCase() === 'all');
/** A datetime-local value read in the plant zone, as an ISO instant; null when empty or not a time. */
const instant = (local: string) => (local ? zoneInputToIso(local, siteZone()) : null);
/** The wrapper types `status` as an enum the React package does not export; the values are these words. */
const boxStatus = (on: boolean) => (on ? 'checked' : 'unchecked') as unknown as BoxStatus;

export const BackfillPanel: React.FC<{ dataSourceId: string; sourceName?: string; onClose: () => void }> = ({ dataSourceId, sourceName, onClose }) => {
  const id = useId();
  const me = useAuthStore(s => s.user?.username);
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const [loops, setLoops] = useState('');
  const [allLoops, setAllLoops] = useState(false);
  /** The last answer, with the request it answered. */
  const [preview, setPreview] = useState<{ key: string; data: PreviewResponse } | null>(null);
  const [runId, setRunId] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const runs = useBackfillRuns(!!me);
  const shownId = runId ?? ownActiveRun(runs.data, me, dataSourceId)?.backfillId ?? null;
  const query = useBackfillRun(shownId);
  const run = query.data;
  const statusLost = query.isError && !run;

  const zone = zoneTag();
  const active = isActiveState(run?.state) || (!!shownId && !run && !statusLost);
  const note = run?.state === 'DONE' ? doneNote(run.error) : null;
  const ids = parseLoops(loops);
  const typedAll = !allLoops && saysAll(ids);
  const fromUtc = instant(from);
  const toUtc = instant(to);
  const filled = !!fromUtc && !!toUtc && (allLoops || (ids.length > 0 && !typedAll));
  const request = (): PreviewRequest => {
    const range = { dataSourceId, fromUtc: fromUtc as string, toUtc: toUtc as string };
    return allLoops ? { ...range, allLoops: true } : { ...range, loopIds: ids };
  };
  /** What the fields say now, as the request they would send; null while they cannot be checked. */
  const requestKey = filled ? JSON.stringify(request()) : null;
  const latestKey = useRef(requestKey);
  latestKey.current = requestKey;
  const shown = preview && preview.key === requestKey ? preview.data : null;
  const loadable = !!shown && shown.loops.length > 0;

  const changed = () => {
    setPreview(null);
    setError(null);
  };
  const edit = (set: (v: string) => void) => (e: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => {
    set(e.target.value);
    changed();
  };
  const pickAll = (e: ObcCheckboxChangeEvent) => {
    setAllLoops(String(e.detail.status) === 'checked');
    changed();
  };

  /** A 409 on Start for this user's own run of this source: show that run instead of the refusal. */
  const resume = async (): Promise<boolean> => {
    if (!me) return false;
    try {
      const own = ownActiveRun((await runs.refetch()).data, me, dataSourceId);
      if (own) { setRunId(own.backfillId); setPreview(null); }
      return !!own;
    } catch { return false; }
  };
  const guard = async (fn: () => Promise<void>, opts: { onConflict?: () => Promise<boolean>; stale?: () => boolean } = {}) => {
    setBusy(true);
    setError(null);
    try {
      await fn();
    } catch (err) {
      if (opts.stale?.()) return;
      if (!(isConflict(err) && opts.onConflict && (await opts.onConflict()))) setError(errorText(err));
    } finally {
      setBusy(false);
    }
  };
  const check = () => {
    const key = requestKey as string;
    const body = request();
    const stale = () => latestKey.current !== key;
    setPreview(null);
    return guard(async () => {
      const data = await previewBackfill(body);
      if (!stale()) setPreview({ key, data });
    }, { stale });
  };
  const start = () => guard(async () => { setRunId((await startBackfill(request())).backfillId); setPreview(null); }, { onConflict: resume });
  const cancel = () => guard(async () => { await cancelBackfill(shownId as string); await query.refetch(); });

  const footer = (
    <>
      <ObcButton variant="flat" onClick={onClose}>Close</ObcButton>
      {statusLost && <ObcButton variant="normal" onClick={() => void query.refetch()}>Retry</ObcButton>}
      {isCancellableState(run?.state) && <ObcButton variant="normal" disabled={busy} onClick={() => void cancel()}>Cancel</ObcButton>}
      <ObcButton variant="normal" disabled={!filled || busy} onClick={() => void check()}>Check</ObcButton>
      <ObcButton variant="raised" disabled={!loadable || busy || active} onClick={() => void start()}>Start</ObcButton>
    </>
  );

  return (
    <Dialog open size="wide" title="Backfill" subtitle={sourceName} onClose={onClose} footer={footer}>
      <Part title="Range" help={help('Range', 'The end must be at least 10 minutes in the past. Samples already here are skipped.')}>
        <Grid>
          <Field id={`${id}-f`} label={`From · ${zone}`}>
            <input id={`${id}-f`} type="datetime-local" className="cpm-input" value={from} onChange={edit(setFrom)} />
          </Field>
          <Field id={`${id}-t`} label={`To · ${zone}`}>
            <input id={`${id}-t`} type="datetime-local" className="cpm-input" value={to} onChange={edit(setTo)} />
          </Field>
        </Grid>
        <Field id={`${id}-l`} label="Loops"
          help={<>{help('Loops', 'Loop tags, separated by commas, spaces or new lines.')}<ObcCheckboxItem status={boxStatus(allLoops)} label="All loops" onChange={pickAll} /></>}
          note={typedAll && <p id={`${id}-n`} className="cpm-field__error">Tick All loops instead</p>}>
          <textarea id={`${id}-l`} className="cpm-textarea" rows={3} value={loops} onChange={edit(setLoops)} disabled={allLoops}
            aria-invalid={typedAll || undefined} aria-describedby={typedAll ? `${id}-n` : undefined} />
        </Field>
      </Part>
      {shown && <BackfillPreviewTable preview={shown} />}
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
