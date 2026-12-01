// CHG-234: typed API layer for the OT backfill (/api/ingestion/backfills, ingestion-service, gateway-routed).
// Writes need ingestion.manage. Field names follow the plan's Task 1.5 contract (camelCase on the wire).
// CHG-245: `allLoops: true` (and then no loopIds) asks the server for every active loop of the source.
// CHG-246: the run list finds the user's own running run again; a refusal shows the server's own words.
import axios from 'axios';
import { authedAxios } from '../../../api/http';
import { extractApiError } from '../dataSourcesApi';

const BASE = '/api/ingestion/backfills';

export type RunState = 'QUEUED' | 'LOADING' | 'VERIFYING' | 'LOADED' | 'RECALCULATING' | 'DONE' | 'FAILED' | 'CANCELLED';

/** The words on screen, one per API state, in run order. */
export const STATE_WORDS: Record<RunState, string> = {
  QUEUED: 'Waiting', LOADING: 'Loading', VERIFYING: 'Checking', LOADED: 'Loaded',
  RECALCULATING: 'Recalculating', DONE: 'Done', FAILED: 'Failed', CANCELLED: 'Cancelled',
};
const ENDED: RunState[] = ['DONE', 'FAILED', 'CANCELLED'];
export const isActiveState = (s?: string): boolean => !!s && !ENDED.includes(s as RunState);
/** Final review B (c): a run can be stopped only until its samples are loaded; the backend refuses Cancel after that. */
const CANCELLABLE: RunState[] = ['QUEUED', 'LOADING', 'VERIFYING'];
export const isCancellableState = (s?: string): boolean => !!s && CANCELLABLE.includes(s as RunState);

/** Final review B (d): the short line for a DONE run's note (the raw note goes in the tooltip). */
const DONE_NOTES: Record<string, string> = {
  'results too old to recalculate': 'Too old to recalculate',
  'nothing to load': 'Nothing to load',
  'no registered loop to recalculate': 'No registered loop to recalculate',
  'some results were still arriving': 'Some results were still arriving',
};
export const doneNote = (raw?: string | null): string | null => {
  const note = raw?.trim();
  if (!note) return null;
  return DONE_NOTES[note.toLowerCase()] ?? note.charAt(0).toUpperCase() + note.slice(1);
};

export interface PreviewHour { hourUtc: string; expected: number; onOt: number; inOurs: number; toLoad: number }
export interface PreviewLoop { loopId: string; firstOtUtc?: string | null; lastOtUtc?: string | null; hours: PreviewHour[] }
export interface PreviewResponse { loops: PreviewLoop[]; skipped: { loopId: string; reason: string }[] }
/** Either the typed `loopIds` or `allLoops: true`, never both (CHG-245: the server expands All loops to the active loops). */
export type PreviewRequest = { dataSourceId: string; fromUtc: string; toUtc: string } & ({ loopIds: string[] } | { allLoops: true });

export interface BackfillRun {
  backfillId: string;
  state: RunState;
  /** MANUAL, AUTO or LATE_LIVE (the run list carries it). */
  trigger?: string;
  /** The user who started the run (the run list carries it). */
  createdBy?: string;
  /** The source the run reads (review M-7: the run list carries it from v2.10.2). */
  dataSourceId?: string;
  /** The gaps a run was started for: a gap-list Retry is MANUAL too, and only this tells it apart (when the list carries it). */
  gapIds?: string[] | null;
  /** Samples published to the backfill topic so far (the run register's published_count). */
  publishedCount?: number;
  /** Set once the recalculation is DONE; null before. */
  resultsUpdated?: number | null;
  daysUpdated?: number | null;
  error?: string | null;
  /** CHG-252: the loops on the run, and the loops already loaded (absent on an older server; the tab then names no loops). */
  loopsTotal?: number;
  loopsDone?: number;
}

export const previewBackfill = async (body: PreviewRequest): Promise<PreviewResponse> =>
  (await authedAxios.post<PreviewResponse>(`${BASE}/preview`, body)).data;

export const startBackfill = async (body: PreviewRequest): Promise<{ backfillId: string }> =>
  (await authedAxios.post<{ backfillId: string }>(BASE, body)).data;

export const getBackfill = async (id: string): Promise<BackfillRun> =>
  (await authedAxios.get<BackfillRun>(`${BASE}/${id}`, { skipActivity: true })).data;

export const cancelBackfill = async (id: string): Promise<void> => {
  await authedAxios.post(`${BASE}/${id}/cancel`);
};

/** The newest runs first (the server keeps the list short). */
export const listBackfills = async (): Promise<BackfillRun[]> =>
  (await authedAxios.get<BackfillRun[]>(BASE)).data;

/**
 * CHG-246 / review M-7: this user's own manual run of this source that is still moving, or undefined. A run without a source
 * (an older server), of another source, of another trigger, or started from the gap list is never taken over.
 */
export const ownActiveRun = (runs: BackfillRun[] | undefined, user: string | null | undefined, dataSourceId: string): BackfillRun | undefined => {
  const me = user?.trim().toLowerCase();
  const source = dataSourceId.toLowerCase();   // a Guid: the server may spell it in another case
  if (!me) return undefined;
  return runs?.find(r => r.trigger === 'MANUAL' && !r.gapIds?.length && r.dataSourceId?.toLowerCase() === source
    && isActiveState(r.state) && r.createdBy?.trim().toLowerCase() === me);
};

export const isConflict = (err: unknown): boolean => axios.isAxiosError(err) && err.response?.status === 409;

/** CHG-246 (T1): the server's own words for any refusal (400, 409 and the rest); a short plain line only when it sent none. */
export const errorText = (err: unknown): string => {
  if (axios.isAxiosError(err)) {
    const said = (err.response?.data as { error?: unknown } | undefined)?.error;
    if (typeof said === 'string' && said.trim()) return said;
    const status = err.response?.status;
    if (status === 409) return 'Another backfill is running';
    if (status == null || status >= 500) return 'The server did not answer. Try again.';
  }
  return extractApiError(err).message;
};
