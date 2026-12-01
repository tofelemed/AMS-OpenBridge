// CHG-234: one backfill run, refreshed every 5 s while it is still moving and not at all once it has ended.
// CHG-246: the run list, read once when the panel opens, so the panel finds the user's own running run again.
import { useQuery } from '@tanstack/react-query';
import { getBackfill, isActiveState, listBackfills, type BackfillRun } from './backfillApi';

export const POLL_MS = 5000;

export function useBackfillRun(id: string | null) {
  return useQuery<BackfillRun>({
    queryKey: ['backfill-run', id],
    queryFn: () => getBackfill(id as string),
    enabled: !!id,
    refetchInterval: query => (isActiveState(query.state.data?.state) ? POLL_MS : false),
  });
}

/** Read on open only (no interval, no refetch on focus); dropped as soon as the panel closes, so a reopen reads it fresh. */
export function useBackfillRuns(enabled: boolean) {
  return useQuery<BackfillRun[]>({
    queryKey: ['backfill-runs'],
    queryFn: listBackfills,
    enabled,
    gcTime: 0,
    refetchOnWindowFocus: false,
  });
}
