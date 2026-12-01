// CHG-251 (Backfill tab design, 1 Dec): a gap row follows the backfill its Retry started. Each run is read every POLL_MS while it
// moves (the same query key as the Backfill tab's run); when one ends, the gap list is read again so the row shows the gap's new
// state. A FAILED run leaves "Failed: <reason>" for the row's message line until the row's next action. A run whose state cannot be
// read leaves the row as the list shows it (the read keeps trying, so the row picks the run up again when it answers).
import { useEffect, useRef, useState } from 'react';
import { useQueries, useQueryClient } from '@tanstack/react-query';
import { getBackfill, isActiveState, type BackfillRun } from '../../Administration/backfill/backfillApi';
import { POLL_MS } from '../../Administration/backfill/useBackfillRun';

export interface GapRun {
  /** The run is still moving: the row shows its progress and offers no action. */
  moving: boolean;
  /** Samples loaded so far, once the run has answered. */
  published?: number;
  /** "Failed: <reason>" for a run that ended FAILED. */
  failed?: string;
}

/** Before the first answer the run counts as moving; a read that failed with nothing known leaves the row alone. */
const stateOf = (read: { data?: BackfillRun; isError: boolean } | undefined): GapRun | undefined => {
  const run = read?.data;
  if (!run) return read && !read.isError ? { moving: true } : undefined;
  if (isActiveState(run.state)) return { moving: true, published: run.publishedCount };
  if (run.state !== 'FAILED') return { moving: false };
  const reason = run.error?.trim();
  return { moving: false, failed: reason ? `Failed: ${reason}` : 'Failed' };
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
      // until it answers, and while it moves
      refetchInterval: (q: { state: { data?: BackfillRun } }) => (!q.state.data || isActiveState(q.state.data.state) ? POLL_MS : false),
    })),
  });

  const byGap = new Map(followed.map(([gapId], i) => [gapId, stateOf(reads[i])]));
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
