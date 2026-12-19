/**
 * CHG-377 (loop types Phase 6B round 2a): the Performance list's loop types - the role filter (?role=single|master|slave|ratio|split|override|ff (CHG-386), in the
 * address like the other shareable filters), each row's role / normal mode / counted-on facts, and the rows the role keeps.
 * One shared read (the structure list, Phase 6A useStructures); the rest rides the heatmap rows. The filter shows only where a
 * loop in the list is in a confirmed cascade, or the address already asks for a role.
 */
import { useCallback, useMemo } from 'react';
import type { CpmHeatmapLoop } from '../../../api/cpmApi';
import { useStructures } from '../../../hooks/useLoopTypes';
import { matchesRole, parseRoleFilter, perfLoopTypes, roleCounts, type RoleFilter } from './perfLoopTypes';

export function usePerfLoopTypes(rows: CpmHeatmapLoop[], params: URLSearchParams, write: (mutate: (p: URLSearchParams) => void) => void) {
  const structures = useStructures();
  const role = parseRoleFilter(params.get('role'));
  const types = useMemo(() => perfLoopTypes(rows, structures.data), [rows, structures.data]);
  const counts = useMemo(() => roleCounts(rows, types), [rows, types]);
  const filtered = useMemo(
    () => (role ? rows.filter(r => matchesRole(types.get(r.loopId.toUpperCase()), role)) : rows), [rows, types, role]);
  const loopTypeOf = useCallback((loopId: string) => types.get(loopId.toUpperCase()), [types]);
  const setRole = useCallback((v: RoleFilter) => write(p => {
    if (v) p.set('role', v); else p.delete('role');
    p.delete('page');
  }), [write]);
  // CHG-386: also where a loop is a judged ratio / split-range / override / feedforward member
  const showFilter = !!role || counts.master + counts.slave + counts.ratio + counts.split + counts.override + counts.ff > 0;
  return { role, setRole, counts, filtered, loopTypeOf, showFilter };
}
