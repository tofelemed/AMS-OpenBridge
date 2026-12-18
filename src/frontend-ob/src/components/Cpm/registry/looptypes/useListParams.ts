/**
 * CHG-329 (loop types Phase 6A, owner change of 18 Dec to decision 10: no side drawers): the Structures and Instruments lists keep
 * their filters and page in the address, so a structure's or a device's own page can return to the same list ("‹ Structures").
 * Each list has its own prefixed keys (sq, skind, … / dq, dstate, …) so the Loops tab's own filters are never touched.
 */
import { useCallback, useMemo } from 'react';
import { useSearchParams } from 'react-router-dom';

export function useListParams<K extends string>(defaults: Record<K, string>) {
  const [params, setParams] = useSearchParams();
  const values = useMemo(() => {
    const out = {} as Record<K, string>;
    for (const k of Object.keys(defaults) as K[]) out[k] = params.get(k) ?? defaults[k];
    return out;
    // The defaults are a module constant at every call site.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [params]);
  /** Sets the given keys (a default value removes the key) in one history entry, replacing the current one. */
  const update = useCallback((patch: Partial<Record<K, string>>) => {
    setParams(p => {
      const q = new URLSearchParams(p);
      for (const [k, v] of Object.entries(patch) as Array<[K, string]>) {
        if (!v || v === defaults[k]) q.delete(k); else q.set(k, v);
      }
      return q;
    }, { replace: true });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [setParams]);
  return [values, update, params] as const;
}
