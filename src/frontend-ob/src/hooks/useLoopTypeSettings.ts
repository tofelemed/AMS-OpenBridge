/**
 * CHG-435 (loop types R02 SME fixes, screens UI-2): the required duty of one loop (cplm-api CHG-420). One read per loop form,
 * only for a registered loop; it degrades quietly (no retry, the field hides) on an older cplm-api without the endpoint. A save
 * writes the answer into the cache.
 */
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { getRequiredDuty, setRequiredDuty } from '../api/cpm/looptypeSettings';

export const DUTY_KEY = (loopId: string) => ['cpm', 'required-duty', loopId.toUpperCase()] as const;

export const useRequiredDuty = (loopId: string | undefined, enabled = true) =>
  useQuery({
    queryKey: DUTY_KEY(loopId ?? ''),
    queryFn: () => getRequiredDuty(loopId!),
    enabled: enabled && !!loopId,
    staleTime: 30_000,
    retry: false,
  });

export function useSetRequiredDuty() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: setRequiredDuty,
    onSuccess: v => { qc.setQueryData(DUTY_KEY(v.loopId), v); },
  });
}
