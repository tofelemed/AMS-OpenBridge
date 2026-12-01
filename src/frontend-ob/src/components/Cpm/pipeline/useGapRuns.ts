// CHG-251 (Backfill tab design, 1 Dec): a gap row follows the backfill its Retry started. Each run is read every POLL_MS while it
// moves (the same query key as the Backfill tab's run); when one ends, the gap list is read again.
// Review I-1: the server moves a closed gap out of LOADING only at its scheduler's next check (up to 15 min after the run ended),
// so the row keeps the run's result (DONE with its samples, FAILED with its reason) until the row's next action; GapList decides
// where it shows.
// Review M-8: a run whose status cannot be read READ_TRIES times in a row (POLL_MS apart) is no longer read, and the row says so.
import { useEffect, useRef, useState } from 'react';
import { useQueries, useQueryClient } from '@tanstack/react-query';
import { getBackfill, isActiveState, type BackfillRun } from '../../Administration/backfill/backfillApi';
import { POLL_MS } from '../../Administration/backfill/useBackfillRun';

/** Reads of a run's status that may fail in a row before the row stops following it. */
export const READ_TRIES = 3;

export interface GapRun {
  /** The backfill the row's Retry started. */
  backfillId: string;
  /** The run is still moving: the row shows its progress and offers no action. */
  moving: boolean;
  /** Samples loaded so far (moving) or in all (DONE), once the run has answered. */
  published?: number;
  /** How the run ended; a CANCELLED run leaves the row as the list shows it. */
  ended?: 'DONE' | 'FAILED';
  /** The reason of a FAILED run. */
  reason?: string;
  /** Its status could not be read READ_TRIES times in a row: it is no longer read. */
  lost?: boolean;
}

/** Before the first answer (and while a failed read is tried again) the run counts as moving. */
const stateOf = (backfillId: string, read: { data?: BackfillRun; isError: boolean } | undefined): GapRun => {
  if (read?.isError) return { backfillId, moving: false, lost: true };
  const run = read?.data;
  if (!run) return { backfillId, moving: true };
  if (isActiveState(run.state)) return { backfillId, moving: true, published: run.publishedCount };
  if (run.state === 'DONE') return { backfillId, moving: false, ended: 'DONE', published: run.publishedCount };
  if (run.state === 'FAILED') return { backfillId, moving: false, ended: 'FAILED', reason: run.error?.trim() || 'The backfill did not finish' };
  return { backfillId, moving: false };
};

export function useGapRuns(gapsKey: readonly unknown[]) {
  const qc = useQueryClient();
  /** gapId → the backfill its Retry started. */
  const [runs, setRuns] = useState<Record<string, string>>({});
  const followed = Object.entries(runs);
  const reads = useQueries({
    queries: followed.map(([, id]) => ({
      queryKey: ['backfill-run', id],
      queryFn: () => getBackfill(id),
      // one read = up to READ_TRIES tries POLL_MS apart; only when all fail is the read an error
      retry: READ_TRIES - 1,
      retryDelay: POLL_MS,
      // until it answers, and while it moves; never again once its status could not be read
      refetchInterval: (q: { state: { data?: BackfillRun; status: string } }) =>
        (q.state.status !== 'error' && (!q.state.data || isActiveState(q.state.data.state)) ? POLL_MS : false),
    })),
  });

  const byGap = new Map(followed.map(([gapId, id], i) => [gapId, stateOf(id, reads[i])]));
  const ended = followed.filter(([gapId]) => byGap.get(gapId)?.moving === false).map(([, id]) => id).join(',');
  const refreshed = useRef(new Set<string>());
  useEffect(() => {
    const fresh = ended.split(',').filter(id => id && !refreshed.current.has(id));
    if (fresh.length === 0) return;
    fresh.forEach(id => refreshed.current.add(id));
    void qc.invalidateQueries({ queryKey: gapsKey });
  }, [ended, gapsKey, qc]);

  return {
    follow: (gapId: string, backfillId: string) => setRuns(r => ({ ...r, [gapId]: backfillId })),
    drop: (gapId: string) => setRuns(r => (gapId in r ? Object.fromEntries(Object.entries(r).filter(([g]) => g !== gapId)) : r)),
    of: (gapId: string): GapRun | undefined => byGap.get(gapId),
  };
}
