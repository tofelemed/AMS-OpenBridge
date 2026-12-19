/**
 * CHG-435 (loop types R02 SME fixes, screens UI-2): the required duty of one loop (cplm-api CHG-420). One read per loop form,
 * only for a registered loop; it degrades quietly (no retry, the field hides) on an older cplm-api without the endpoint. A save
 * writes the answer into the cache.
 * CHG-428: the loop class (cplm-api CHG-415) the same way: one read per loop form, quiet on a 404 / older cplm-api.
 */
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { getLoopClass, getRequiredDuty, setLoopClass, setRequiredDuty } from '../api/cpm/looptypeSettings';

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

export const LOOP_CLASS_KEY = (loopId: string) => ['cpm', 'loop-class', loopId.toUpperCase()] as const;

/** CHG-428 */
export const useLoopClass = (loopId: string | undefined, enabled = true) =>
  useQuery({
    queryKey: LOOP_CLASS_KEY(loopId ?? ''),
    queryFn: () => getLoopClass(loopId!),
    enabled: enabled && !!loopId,
    staleTime: 30_000,
    retry: false,
  });

/** CHG-428 */
export function useSetLoopClass() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: setLoopClass,
    onSuccess: v => { qc.setQueryData(LOOP_CLASS_KEY(v.loopId), v); },
  });
}
