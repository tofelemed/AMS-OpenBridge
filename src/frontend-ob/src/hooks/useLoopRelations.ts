/**
 * CHG-331 (loop types Phase 6B round 1): what every loop page knows about a loop's structure and devices, from reads the app
 * already shares. A loop's memberships come from the ONE structure list (Phase 6A useStructures), never a read per loop; its
 * devices from its links plus the ONE device list (Phase 6A useInstruments, which carries each device's state). The cascade
 * state, its cause and the pair measures come from the engine's results (the gate matrix's `cascade`), never re-derived here.
 */
import { useMemo } from 'react';
import { useQueries, useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import type { ControlStructure, MemberRole, StructureKind } from '../api/cpm/structures';
import type { InstrumentHealth, InstrumentLink, InstrumentRecord } from '../api/cpm/instruments';
import { getHealthHistory } from '../api/cpm/instruments';
import * as lt from '../api/cpm/looptypes';
import { useInstruments, useLoopLinks, useStructures } from './useLoopTypes';

export const LR_KEYS = {
  cascadeResponse: (id: string) => ['cpm', 'structures', id, 'response'] as const,
  roleDefaults: ['cpm', 'structures', 'role-defaults'] as const,
  healthMode: ['cpm', 'instruments', 'health-mode'] as const,
  healthModeHistory: ['cpm', 'instruments', 'health-mode', 'history'] as const,
  healthEffects: (q: lt.HealthEffectQuery) => ['cpm', 'instruments', 'health-effects', q] as const,
  deviceHealthHistory: (tag: string) => ['cpm', 'instruments', 'one', tag, 'health'] as const,
};

/** One structure this loop is in (open = confirmed and not ended, or waiting for confirmation). */
export interface LoopMembership {
  structure: ControlStructure;
  kind: StructureKind;
  role: MemberRole;
  /** Waiting for a second person to confirm it: the engine does not use it yet. */
  waiting: boolean;
  /** The other loops of the structure, in their stored order. */
  partners: Array<{ loopId: string; role: MemberRole }>;
}

const isOpen = (s: ControlStructure, now: number) =>
  s.status === 'PROPOSED' || (s.status === 'CONFIRMED' && (!s.validTo || Date.parse(s.validTo) > now));

/** The open memberships of a loop, from the shared structure list (pure, for tests). */
export function membershipsOf(structures: ControlStructure[] | undefined, loopId: string | null | undefined, now = Date.now()): LoopMembership[] {
  if (!structures || !loopId) return [];
  const key = loopId.toUpperCase();
  const out: LoopMembership[] = [];
  for (const s of structures) {
    if (!isOpen(s, now)) continue;
    const me = s.members.find(m => m.loopId.toUpperCase() === key);
    if (!me) continue;
    out.push({
      structure: s, kind: s.kind, role: me.role, waiting: s.status === 'PROPOSED',
      partners: s.members.filter(m => m.loopId.toUpperCase() !== key).map(m => ({ loopId: m.loopId, role: m.role })),
    });
  }
  // confirmed first, then cascades first: the header names the one the engine uses
  return out.sort((a, b) => Number(a.waiting) - Number(b.waiting) || Number(b.kind === 'CASCADE') - Number(a.kind === 'CASCADE'));
}

/** The loop's first confirmed ratio / split range / override / feedforward membership (CHG-384, Phase 5), or null. */
export const typedMembershipOf = (all: LoopMembership[]): LoopMembership | null =>
  all.find(m => m.kind !== 'CASCADE' && !m.waiting) ?? null;

/** The loop's memberships, its confirmed cascade (judged as a pair) and (CHG-384) its first confirmed Phase 5 membership. */
export function useLoopMembership(loopId: string | null | undefined) {
  const q = useStructures();
  return useMemo(() => {
    const all = membershipsOf(q.data, loopId);
    const cascade = all.find(m => m.kind === 'CASCADE' && !m.waiting) ?? null;
    const typed = typedMembershipOf(all);
    return { memberships: all, cascade, typed, partnerId: cascade?.partners[0]?.loopId ?? null, isLoading: q.isLoading, isError: q.isError };
  }, [q.data, q.isLoading, q.isError, loopId]);
}

export const useCascadeResponse = (structureId: string | null | undefined) =>
  useQuery({
    queryKey: LR_KEYS.cascadeResponse(structureId ?? ''), queryFn: () => lt.getCascadeResponse(structureId!),
    enabled: !!structureId, staleTime: 60_000,
  });

export const useRoleDefaults = (enabled = true) =>
  useQuery({ queryKey: LR_KEYS.roleDefaults, queryFn: lt.getRoleDefaults, enabled, staleTime: 10 * 60_000 });

export const useHealthMode = (enabled = true) =>
  useQuery({ queryKey: LR_KEYS.healthMode, queryFn: lt.getHealthMode, enabled, staleTime: 30_000 });

export const useHealthModeHistory = (enabled = true) =>
  useQuery({ queryKey: LR_KEYS.healthModeHistory, queryFn: () => lt.getHealthModeHistory(), enabled, staleTime: 30_000 });

export const useHealthEffects = (q: lt.HealthEffectQuery, enabled = true) =>
  useQuery({ queryKey: LR_KEYS.healthEffects(q), queryFn: () => lt.getHealthEffects(q), enabled, staleTime: 30_000 });

/** A switch refreshes the overview and its history. */
export function useSetHealthMode() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: lt.setHealthMode,
    onSuccess: () => { void qc.invalidateQueries({ queryKey: LR_KEYS.healthMode }); },
  });
}

/** One device linked to one of the loop's signals, with the device's facts and its state now. */
export interface SignalDevice {
  link: InstrumentLink;
  device: InstrumentRecord | null;
  health: InstrumentHealth | null;
}

/** The loop's devices in force now, by signal role (PV, VP, OP, ...), from its links and the shared device list. */
export function devicesBySignal(links: InstrumentLink[] | undefined, devices: Array<{ device: InstrumentRecord; health?: InstrumentHealth | null }> | undefined,
  now = Date.now()): Map<string, SignalDevice[]> {
  const out = new Map<string, SignalDevice[]>();
  for (const l of links ?? []) {
    if (l.validTo && Date.parse(l.validTo) <= now) continue;
    if (Date.parse(l.validFrom) > now) continue;
    const item = devices?.find(d => d.device.tagKey === l.tagKey);
    const role = l.signalRole.toUpperCase();
    out.set(role, [...(out.get(role) ?? []), { link: l, device: item?.device ?? null, health: item?.health ?? null }]);
  }
  return out;
}

/** The loop's linked devices now, by signal role. Two shared reads (the loop's links and the device list). */
export function useLoopDevices(loopId: string | null | undefined) {
  const links = useLoopLinks(loopId ?? undefined);
  const devices = useInstruments();
  const bySignal = useMemo(() => devicesBySignal(links.data, devices.data), [links.data, devices.data]);
  return { bySignal, links: links.data ?? [], isLoading: links.isLoading || devices.isLoading, isError: links.isError || devices.isError };
}

/** The state history of a few devices (a loop's linked devices: one read per device, at most a handful). */
export function useDeviceHealthHistories(tags: string[], limit = 200) {
  const qs = useQueries({
    queries: tags.map(tag => ({
      queryKey: [...LR_KEYS.deviceHealthHistory(tag), limit], queryFn: () => getHealthHistory(tag, limit), staleTime: 60_000,
    })),
  });
  return tags.map((tag, i) => ({ tag, rows: qs[i]?.data ?? [], isLoading: !!qs[i]?.isLoading, isError: !!qs[i]?.isError }));
}
