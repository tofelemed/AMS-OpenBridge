// CHG-234: typed API layer for the OT backfill (/api/ingestion/backfills, ingestion-service, gateway-routed).
// Writes need ingestion.manage. Field names follow the plan's Task 1.5 contract (camelCase on the wire).
import axios from 'axios';
import { authedAxios } from '../../../api/http';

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
export interface PreviewRequest { dataSourceId: string; loopIds: string[]; fromUtc: string; toUtc: string }

export interface BackfillRun {
  backfillId: string;
  state: RunState;
  /** Samples published to the backfill topic so far (the run register's published_count). */
  publishedCount?: number;
  /** Set once the recalculation is DONE; null before. */
  resultsUpdated?: number | null;
  daysUpdated?: number | null;
  error?: string | null;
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

export const isConflict = (err: unknown): boolean => axios.isAxiosError(err) && err.response?.status === 409;
