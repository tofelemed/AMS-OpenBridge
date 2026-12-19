/**
 * CHG-435..439 (loop types R02 SME fixes, screens UI-2): the settings the R02 engine reads, as the Loop Registry screens send and
 * read them. Kept apart from the Phase 6A / 6B clients (structures.ts, instruments.ts, looptypes.ts) so this round only adds.
 * - CHG-435 required duty (cplm-api CHG-420, RequiredDuties.cs): GET / PUT /loops/{loopId}/required-duty. Kind ALWAYS or
 *   EXCEPT_MODES with the approved modes; a blank kind clears it (not declared). Reading needs analytics.view, setting cpm.manage;
 *   a retired loop is refused (409) and an unknown loop is 404, each with a plain sentence.
 * - CHG-436..438 structure settings (cplm-api StructureSettings / StructureSettingsReader, R02 B; CASCADE link settings R02 L2):
 *   the value types of the new keys (they ride in the structure's `parameters`).
 * - CHG-439 instrument freshness (cplm-api CHG-412): the fields the instrument list adds to a device's state.
 * - CHG-428 loop class (cplm-api CHG-415, LoopClasses.cs): GET / PUT /loops/{loopId}/loop-class. The measurement kind and the
 *   operation class; DIRECT / CONTINUOUS = not declared (GET answers them when nothing is). Reading needs analytics.view, setting
 *   cpm.manage; an unknown loop is 404.
 */
import { apiJson } from '../apiFetch';
import { CPM_BASE } from './base';
import type { InstrumentHealth } from './instruments';

export type DutyKind = 'ALWAYS' | 'EXCEPT_MODES';

/** The approved exception modes cplm-api accepts (RequiredDuties.Modes: the engine's mode words). */
export const DUTY_MODES = ['OS', 'IMAN', 'TRK', 'MAN', 'AUT', 'CAS', 'PRD', 'RCAS', 'ROUT', 'SUP'] as const;
export type DutyMode = typeof DUTY_MODES[number];

/** GET / PUT answer: kind null = not declared. */
export interface RequiredDuty { loopId: string; kind: DutyKind | null; exceptModes?: string[] | null }
/** PUT body: kind null (or blank) clears the declaration. */
export interface RequiredDutyRequest { kind: DutyKind | null; exceptModes?: string[] | null }

const dutyUrl = (loopId: string) => `${CPM_BASE}/loops/${encodeURIComponent(loopId)}/required-duty`;

export const getRequiredDuty = (loopId: string) => apiJson<RequiredDuty>(dutyUrl(loopId));

export const setRequiredDuty = ({ loopId, req }: { loopId: string; req: RequiredDutyRequest }) =>
  apiJson<RequiredDuty>(dutyUrl(loopId), { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req) });

/** CHG-428: the measurement kinds and operation classes cplm-api accepts (the first of each is the default). */
export const MEASUREMENT_KINDS = ['DIRECT', 'VOTED_2OO3', 'MEDIAN_SELECTED', 'COMPENSATED'] as const;
export const OPERATION_CLASSES = ['CONTINUOUS', 'BATCH_RECIPE'] as const;

/** CHG-428: GET / PUT answer, always the effective words. */
export interface LoopClass { loopId: string; measurementKind: string; operationClass: string }
/** CHG-428: PUT body; the default word (or blank) clears that half. */
export interface LoopClassRequest { measurementKind: string | null; operationClass: string | null }

const classUrl = (loopId: string) => `${CPM_BASE}/loops/${encodeURIComponent(loopId)}/loop-class`;

export const getLoopClass = (loopId: string) => apiJson<LoopClass>(classUrl(loopId));

export const setLoopClass = ({ loopId, req }: { loopId: string; req: LoopClassRequest }) =>
  apiJson<LoopClass>(classUrl(loopId), { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req) });

/** CHG-437: one valve of a split range's list (used instead of the valve A / B points). */
export interface SplitBranch { name: string; closedAt: number; openAt: number; available?: boolean }

/** CHG-439: a device state with the R02 freshness fields (absent on an older cplm-api). */
export type InstrumentHealthR02 = InstrumentHealth & {
  /** When the source last observed a real state (not when CPA received a message). */
  lastObservedAt?: string | null;
  /** CHANGE_ONLY = the device sends only on a change (no heartbeat); IMPORTED = from the device list only. */
  freshnessBasis?: 'CHANGE_ONLY' | 'IMPORTED' | string | null;
  /** The age of the last observation when the list was read, seconds. */
  observationAgeSeconds?: number | null;
};
