/**
 * CHG-251: the Backfill tab's state, Range → What's missing → Result. The rules are the old dialog's (CHG-234/245/246/247):
 * - From and To are read in the plant zone; All loops sends `allLoops: true` and no ids; a typed "all" is refused, never sent.
 * - The Range step's Next is the Check. Its answer is kept only while the fields still say what was checked (review I-2: a late
 *   answer or refusal is dropped), and any edit clears it, so What's missing and Start wait for a new Check.
 * - Start sends exactly what was checked; it stays off when no loop can be loaded (CHG-247). Every refusal shows the server's
 *   own words; a 409 for the user's own run shows that run instead (CHG-246).
 * - Opening the tab while the user's own run is moving lands on Result for it: a MANUAL run of a plant history source, with no
 *   gapIds, started by this user (review M-7). New backfill returns to Range with the inputs cleared.
 * - During that run Range and What's missing stay open and the Check works; Start stays off until the run has ended, and Result
 *   keeps showing the run (owner, 1 Dec; review M-1).
 * Plant history sources are the active IOTDB sources; with several, the user picks one. An IOTDB source that is turned off only
 * changes the line shown when there is none (review M-10).
 */
import { useRef, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { siteZone, zoneInputToIso } from '../../../cpa/siteTime';
import { useAuthStore } from '../../../store/authStore';
import { listDataSources, type DataSourceDto } from '../dataSourcesApi';
import {
  cancelBackfill, errorText, isActiveState, isCancellableState, isConflict, ownActiveRun, previewBackfill, startBackfill,
  type BackfillRun, type PreviewRequest, type PreviewResponse,
} from './backfillApi';
import { useBackfillRun, useBackfillRuns } from './useBackfillRun';

export type Step = 'range' | 'missing' | 'result';

/** Loop tags as typed: commas, semicolons, spaces or new lines between them. */
const parseLoops = (text: string) => [...new Set(text.split(/[\s,;]+/).filter(Boolean))];
/** "all" among the typed tags ("All loops") is the tick box's job, never a loop id. */
const saysAll = (ids: string[]) => ids.some(t => t.toLowerCase() === 'all');
/** A datetime-local value read in the plant zone, as an ISO instant; null when empty or not a time. */
const instant = (local: string) => (local ? zoneInputToIso(local, siteZone()) : null);
const isPlantHistory = (s: DataSourceDto) => s.sourceType === 'IOTDB' && s.isActive;
/** Every plant history source and whether one is turned off, from the data source list. */
const plantHistory = (list: DataSourceDto[]) => ({
  active: list.filter(isPlantHistory),
  off: list.some(s => s.sourceType === 'IOTDB' && !s.isActive),
});
/** A Guid: the server may spell it in another case. */
const sameId = (a?: string | null, b?: string | null) => !!a && !!b && a.toLowerCase() === b.toLowerCase();
/** The user's own moving run on one of these sources (ownActiveRun's rule, source by source). */
const ownRunOn = (runs: BackfillRun[] | undefined, me: string | undefined, sources: DataSourceDto[]) =>
  sources.map(s => ownActiveRun(runs, me, s.configId)).find(Boolean);

export function useBackfillFlow() {
  const me = useAuthStore(s => s.user?.username);
  const sourcesQuery = useQuery({ queryKey: ['backfill-sources'], queryFn: listDataSources, select: plantHistory });
  const sources = sourcesQuery.data?.active ?? [];
  const [chosen, setChosen] = useState<string | null>(null);
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const [loops, setLoops] = useState('');
  const [allLoops, setAllLoops] = useState(false);
  /** The step the user went to; null until then (Result when a run is shown, else Range). */
  const [step, setStep] = useState<Step | null>(null);
  /** Next was pressed on Range: its problem shows from then on. */
  const [tried, setTried] = useState(false);
  /** The last Check's answer, with the request it answered. */
  const [preview, setPreview] = useState<{ key: string; data: PreviewResponse } | null>(null);
  const [runId, setRunId] = useState<string | null>(null);
  /** New backfill was pressed: the run found on opening is not shown again. */
  const [resumeOff, setResumeOff] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const runs = useBackfillRuns(!!me);
  const resumed = !runId && !resumeOff ? ownRunOn(runs.data, me, sources) : undefined;
  const shownId = runId ?? resumed?.backfillId ?? null;
  const query = useBackfillRun(shownId);
  const run = query.data;
  const statusLost = query.isError && !run;
  const source = sources.find(s => s.configId === chosen) ?? sources.find(s => sameId(s.configId, resumed?.dataSourceId)) ?? sources[0];

  const ids = parseLoops(loops);
  const typedAll = !allLoops && saysAll(ids);
  const fromUtc = instant(from);
  const toUtc = instant(to);
  const problem = !fromUtc || !toUtc ? 'From and To are required'
    : !allLoops && ids.length === 0 ? 'Enter at least one loop or tick All loops' : null;
  const ready = !!source && !problem && !typedAll;
  const request = (): PreviewRequest => {
    const range = { dataSourceId: (source as DataSourceDto).configId, fromUtc: fromUtc as string, toUtc: toUtc as string };
    return allLoops ? { ...range, allLoops: true } : { ...range, loopIds: ids };
  };
  /** What the fields say now, as the request they would send; null while they cannot be checked. */
  const requestKey = ready ? JSON.stringify(request()) : null;
  const latestKey = useRef(requestKey);
  latestKey.current = requestKey;
  const shown = preview && preview.key === requestKey ? preview.data : null;
  const wanted: Step = step ?? (shownId ? 'result' : 'range');
  const view: Step = (wanted === 'result' && !shownId) || (wanted === 'missing' && !shown) ? 'range' : wanted;
  /** The shown run (the user's own) still moves, or its first status read is on its way. */
  const active = isActiveState(run?.state) || (!!shownId && !run && !statusLost);

  const changed = () => {
    setPreview(null);
    setError(null);
  };
  const edit = <T,>(set: (v: T) => void) => (value: T) => {
    set(value);
    changed();
  };
  const clearInputs = () => {
    setFrom('');
    setTo('');
    setLoops('');
    setAllLoops(false);
    setTried(false);
    changed();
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
  /** A 409 on Start for this user's own run: show that run instead of the refusal. */
  const resume = async (): Promise<boolean> => {
    if (!me) return false;
    try {
      const own = ownRunOn((await runs.refetch()).data, me, sources);
      if (own) {
        setRunId(own.backfillId);
        setChosen(sources.find(s => sameId(s.configId, own.dataSourceId))?.configId ?? null);
        setPreview(null);
        setStep('result');
      }
      return !!own;
    } catch { return false; }
  };

  const next = () => {
    setTried(true);
    if (!ready) return;
    const key = requestKey as string;
    const body = request();
    const stale = () => latestKey.current !== key;
    setPreview(null);
    void guard(async () => {
      const data = await previewBackfill(body);
      if (stale()) return;
      setPreview({ key, data });
      setStep('missing');
    }, { stale });
  };
  const start = () => guard(async () => {
    setRunId((await startBackfill(request())).backfillId);
    setPreview(null);
    setStep('result');
  }, { onConflict: resume });
  const cancel = () => guard(async () => {
    await cancelBackfill(shownId as string);
    await query.refetch();
  });
  const goTo = (target: Step) => {
    if ((target === 'result' && !shownId) || (target === 'missing' && !shown)) return;
    setError(null);
    setStep(target);
  };
  const newBackfill = () => {
    setChosen(source?.configId ?? null);
    setRunId(null);
    setResumeOff(true);
    clearInputs();
    setStep('range');
  };

  return {
    sources, sourcesLoading: sourcesQuery.isLoading, sourcesError: sourcesQuery.error, source,
    sourceOff: !!sourcesQuery.data?.off,
    setSource: edit<string>(setChosen),
    from, to, loops, allLoops, typedAll,
    setFrom: edit(setFrom), setTo: edit(setTo), setLoops: edit(setLoops), setAllLoops: edit(setAllLoops),
    view, goTo, back: () => goTo('range'), next, reset: clearInputs,
    problem: tried ? problem : null, error, busy,
    shown, canStart: !!shown && shown.loops.length > 0 && !active, start,
    hasRun: !!shownId, run, statusLost, retryStatus: () => void query.refetch(), cancel, newBackfill,
    cancellable: isCancellableState(run?.state), active,
  };
}

export type BackfillFlow = ReturnType<typeof useBackfillFlow>;
