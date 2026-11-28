// CHG-234: one backfill run, refreshed every 5 s while it is still moving and not at all once it has ended.
import { useQuery } from '@tanstack/react-query';
import { getBackfill, isActiveState, type BackfillRun } from './backfillApi';

export const POLL_MS = 5000;

export function useBackfillRun(id: string | null) {
  return useQuery<BackfillRun>({
    queryKey: ['backfill-run', id],
    queryFn: () => getBackfill(id as string),
    enabled: !!id,
    refetchInterval: query => (isActiveState(query.state.data?.state) ? POLL_MS : false),
  });
}
