/**
 * CHG-333 (loop types Phase 6B round 1): the cascade state over the last 24 hours for the Pair view. The Explorer makes no
 * window-summary read of its own, so this is ONE read of the loop's window summaries (`?projection=summary`, ~0.5 KB a
 * window; 24 h at one window every 15 minutes is 96), only for a loop in a confirmed cascade. The range is fixed when the
 * read runs and travels with its answer, so the band and its data always agree. A 404 or an older server (no `cascade` on
 * the summaries) gives no segments, and the band is simply not drawn.
 */
import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { ApiError } from '../../../../api/apiFetch';
import { getWindowSummaries } from '../../../../api/cpm/gates';
import { cascadeSegments, type StateSegment } from '../../looptypes/stateSegments';

export const PAIR_SPAN_MS = 24 * 3_600_000;
/** 24 h of windows at one every 15 minutes, with room for a late one. */
const PAIR_LIMIT = 100;

export const pairWindowsKey = (loopId: string, windowKind: string) => ['cpm', 'pair-windows', loopId, windowKind] as const;

export function usePairWindows(loopId: string, windowKind: string, enabled: boolean) {
  const q = useQuery({
    queryKey: pairWindowsKey(loopId, windowKind),
    queryFn: async ({ signal }) => {
      const to = Date.now();
      const from = to - PAIR_SPAN_MS;
      const r = await getWindowSummaries(loopId, windowKind,
        { from: new Date(from).toISOString(), to: new Date(to).toISOString(), limit: PAIR_LIMIT }, signal);
      return { from, to, windows: r.windows };
    },
    enabled,
    staleTime: 60_000,
    retry: (count, err) => !(err instanceof ApiError && err.status === 404) && count < 2,
    meta: { quietOnError: true },
  });
  const segments: StateSegment[] = useMemo(
    () => (q.data ? cascadeSegments(q.data.windows, { from: q.data.from, to: q.data.to }) : []),
    [q.data]);
  return { segments, from: q.data?.from ?? 0, to: q.data?.to ?? 0, isLoading: q.isLoading };
}
