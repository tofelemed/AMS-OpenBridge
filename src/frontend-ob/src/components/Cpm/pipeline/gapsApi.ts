// CHG-234 Task 5.4: typed API layer for the data-gap list (/api/ingestion/gaps, ingestion-service, gateway-routed).
// Reads need ingestion.view; Retry and Dismiss need ingestion.manage. camelCase on the wire.
import { authedAxios } from '../../../api/http';

/** CHG-246: the server's own words for a refused Retry or Dismiss (shared with the Backfill panel). */
export { errorText } from '../../Administration/backfill/backfillApi';

const BASE = '/api/ingestion/gaps';
/** The gap list's query key (CHG-251: a Retry run that ends reads the list again under it). */
export const GAPS_KEY = ['ingestion', 'gaps'] as const;

export type GapState = 'OPEN' | 'CLOSED' | 'WAITING' | 'LOADING' | 'RECALCULATED' | 'NOT_ON_OT' | 'TOO_OLD' | 'DISMISSED';

/** The words on screen, one per API state, in lifecycle order. */
export const GAP_WORDS: Record<GapState, string> = {
  OPEN: 'Open', CLOSED: 'Closed', WAITING: 'Waiting', LOADING: 'Loading', RECALCULATED: 'Recalculated',
  NOT_ON_OT: 'Not available', TOO_OLD: 'Too old', DISMISSED: 'Dismissed',
};
/** Retry and Dismiss are offered on every gap except these two. */
export const isActionable = (s: GapState): boolean => s !== 'RECALCULATED' && s !== 'DISMISSED';

export interface Gap {
  gapId: string;
  dataSourceId: string;
  /** null = the whole source. */
  loopId: string | null;
  startUtc: string;
  /** null while the gap is open. */
  endUtc: string | null;
  state: GapState;
  origin: string;
  reason: string | null;
  backfillId: string | null;
}

export const listGaps = async (params: { state?: string; from?: string } = {}): Promise<Gap[]> =>
  (await authedAxios.get<Gap[]>(BASE, { params, skipActivity: true })).data;

export const retryGap = async (id: string): Promise<{ backfillId: string }> =>
  (await authedAxios.post<{ backfillId: string }>(`${BASE}/${id}/retry`)).data;

export const dismissGap = async (id: string): Promise<void> => {
  await authedAxios.post(`${BASE}/${id}/dismiss`);
};
