/**
 * CHG-312 (loop types Phase 6A): react-query hooks for structures and instruments. The structure list is ONE read shared by the
 * Loop Registry list (each loop's Structure cell), the Structures tab and the loop form, never a read per row. The device list is
 * one read too; its filters and counts are local. Every change refreshes the reads it touches.
 */
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import * as st from '../api/cpm/structures';
import * as ins from '../api/cpm/instruments';

export const LT_KEYS = {
  structures: ['cpm', 'structures'] as const,
  structureHistory: (id: string) => ['cpm', 'structures', id, 'history'] as const,
  normalMode: (loopId: string) => ['cpm', 'normal-mode', loopId] as const,
  instruments: ['cpm', 'instruments'] as const,
  instrument: (tag: string) => ['cpm', 'instruments', 'one', tag] as const,
  coverage: ['cpm', 'instruments', 'coverage'] as const,
  loopLinks: (loopId: string) => ['cpm', 'instruments', 'loop-links', loopId] as const,
  suggestions: (loopId: string) => ['cpm', 'instruments', 'suggestions', loopId] as const,
};

export const useStructures = () => useQuery({ queryKey: LT_KEYS.structures, queryFn: st.listStructures, staleTime: 30_000 });

export const useStructureHistory = (id: string | null) =>
  useQuery({ queryKey: LT_KEYS.structureHistory(id ?? ''), queryFn: () => st.getStructureHistory(id!), enabled: !!id });

export const useNormalMode = (loopId: string | undefined) =>
  useQuery({ queryKey: LT_KEYS.normalMode(loopId ?? ''), queryFn: () => st.getNormalMode(loopId!), enabled: !!loopId });

function useStructureMutation<A, R>(fn: (a: A) => Promise<R>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: fn,
    onSuccess: () => { void qc.invalidateQueries({ queryKey: LT_KEYS.structures }); },
  });
}

export const useCreateStructure = () => useStructureMutation(st.createStructure);
export const useEditStructure = () => useStructureMutation(st.editStructure);
export const useDecideStructure = () => useStructureMutation(st.decideStructure);
export const useRetireStructure = () => useStructureMutation(st.retireStructure);

export function useSetNormalMode() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: st.setNormalMode,
    onSuccess: v => { qc.setQueryData(LT_KEYS.normalMode(v.loopId), v); },
  });
}

export const useInstruments = () => useQuery({ queryKey: LT_KEYS.instruments, queryFn: ins.listAllInstruments, staleTime: 30_000 });
/** The list's row for one device when the list was already read (no read of its own): a device page shows it at once. */
export const useCachedInstrument = (tag: string): ins.InstrumentListItem | undefined =>
  useQueryClient().getQueryData<ins.InstrumentListItem[]>(LT_KEYS.instruments)?.find(i => i.device.tagName === tag || i.device.tagKey === tag);
export const useCoverage = () => useQuery({ queryKey: LT_KEYS.coverage, queryFn: ins.getCoverage, staleTime: 30_000 });

export function useInstrument(tag: string | null) {
  const one = useQuery({ queryKey: LT_KEYS.instrument(tag ?? ''), queryFn: () => ins.getInstrument(tag!), enabled: !!tag });
  const health = useQuery({ queryKey: [...LT_KEYS.instrument(tag ?? ''), 'health'], queryFn: () => ins.getHealthHistory(tag!), enabled: !!tag });
  const history = useQuery({ queryKey: [...LT_KEYS.instrument(tag ?? ''), 'history'], queryFn: () => ins.getInstrumentHistory(tag!), enabled: !!tag });
  return { one, health, history };
}

export const useLoopLinks = (loopId: string | undefined) =>
  useQuery({ queryKey: LT_KEYS.loopLinks(loopId ?? ''), queryFn: () => ins.getLoopLinks(loopId!), enabled: !!loopId });
export const useLoopSuggestions = (loopId: string | undefined) =>
  useQuery({ queryKey: LT_KEYS.suggestions(loopId ?? ''), queryFn: () => ins.getLoopSuggestions(loopId!), enabled: !!loopId });

/** The devices that fit a loop's signal (the loop form's picker), read only while the picker shows. */
export const useDeviceOptions = (loopId: string, signalRole: string, kind: ins.LinkKind, enabled: boolean) =>
  useQuery({
    queryKey: ['cpm', 'instruments', 'options', loopId, signalRole, kind],
    queryFn: () => ins.getDeviceOptions({ loopId, signalRole, kind }),
    enabled, staleTime: 30_000,
  });

/** Links, a link's end and an applied import refresh every instrument read (list, coverage, the loop's links). */
function useInstrumentMutation<A, R>(fn: (a: A) => Promise<R>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: fn,
    onSuccess: () => { void qc.invalidateQueries({ queryKey: LT_KEYS.instruments }); },
  });
}

export const useCreateLink = () => useInstrumentMutation(ins.createLink);
export const useEndLink = () => useInstrumentMutation(ins.endLink);
export const useImportDevices = () => useInstrumentMutation(ins.importDevices);
