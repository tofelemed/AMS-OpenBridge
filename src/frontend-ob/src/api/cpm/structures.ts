/**
 * CHG-310 (loop types Phase 6A): the control-structure client (cplm-api CpmStructuresController, design
 * docs/next-release/loop-types-phase1-design.md). Structures tie loops together (a cascade's master and slave, ...); an Engineer
 * proposes, a different person confirms or rejects, an Admin / SuperAdmin decides alone; anyone with cpm.manage may end one.
 * Every refusal carries a plain sentence (ApiError.message) the screens show as it is.
 */
import { apiJson } from '../apiFetch';
import { CPM_BASE } from './base';

export type StructureKind = 'CASCADE' | 'RATIO' | 'SPLIT_RANGE' | 'OVERRIDE' | 'FEEDFORWARD';
export type StructureStatus = 'PROPOSED' | 'CONFIRMED' | 'RETIRED';
export type MemberRole = 'MASTER' | 'SLAVE' | 'RATIO_SLAVE' | 'WILD_FLOW' | 'VALVE_A' | 'VALVE_B' | 'CANDIDATE' | 'FF_INPUT';
export type OutputDrives = 'VALVE' | 'VFD' | 'SLAVE_SP';
export type NormalMode = 'AUT' | 'CAS' | 'RCAS' | 'MAN';

export interface StructureMember {
  loopId: string;
  role: MemberRole;
  outputDrives?: OutputDrives | null;
  parameters?: Record<string, number>;
}

export interface ControlStructure {
  structureId: string;
  kind: StructureKind;
  name: string;
  status: StructureStatus;
  validFrom: string;
  validTo?: string | null;
  parameters?: Record<string, unknown>;
  note?: string | null;
  createdBy: string;
  createdAt: string;
  updatedBy?: string | null;
  updatedAt: string;
  confirmedBy?: string | null;
  confirmedAt?: string | null;
  retiredBy?: string | null;
  retiredAt?: string | null;
  members: StructureMember[];
}

export interface StructureHistoryRow {
  historyId: number;
  structureId: string;
  action: 'PROPOSE' | 'CONFIRM' | 'EDIT' | 'RETIRE' | 'REJECT';
  actor: string;
  at: string;
  note?: string | null;
}

export interface StructureRequest {
  kind: StructureKind;
  name?: string | null;
  validFrom?: string | null;
  note?: string | null;
  members: Array<{ loopId: string; role: MemberRole; outputDrives?: OutputDrives | null }>;
}

/** A create / decision answer: the structure, and a sentence when the outcome differs from the ask. */
export interface StructureResult { structure: ControlStructure; message?: string | null }

const json = (method: string, body: unknown): RequestInit =>
  ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body ?? {}) });

/** Every structure, newest first (the server keeps at most 500 per answer; a plant has a few dozen). */
export const listStructures = () =>
  apiJson<{ count: number; structures: ControlStructure[] }>(`${CPM_BASE}/structures`).then(r => r.structures);

export const getStructureHistory = (id: string) =>
  apiJson<{ structureId: string; count: number; history: StructureHistoryRow[] }>(`${CPM_BASE}/structures/${encodeURIComponent(id)}/history`)
    .then(r => r.history);

export const createStructure = (req: StructureRequest) => apiJson<StructureResult>(`${CPM_BASE}/structures`, json('POST', req));

export const editStructure = ({ id, req }: { id: string; req: StructureRequest }) =>
  apiJson<StructureResult>(`${CPM_BASE}/structures/${encodeURIComponent(id)}`, json('PUT', req));

export const decideStructure = ({ id, decision, note }: { id: string; decision: 'confirm' | 'reject'; note?: string | null }) =>
  apiJson<StructureResult>(`${CPM_BASE}/structures/${encodeURIComponent(id)}/${decision}`, json('POST', { note: note ?? null }));

/** Ends a structure on a day (not in the future); a proposal is withdrawn. Rows are never deleted. */
export const retireStructure = ({ id, validTo, note }: { id: string; validTo?: string | null; note?: string | null }) =>
  apiJson<StructureResult>(`${CPM_BASE}/structures/${encodeURIComponent(id)}/retire`, json('POST', { validTo: validTo ?? null, note: note ?? null }));

export const getNormalMode = (loopId: string) =>
  apiJson<{ loopId: string; normalMode: NormalMode | null }>(`${CPM_BASE}/loops/${encodeURIComponent(loopId)}/normal-mode`);

export const setNormalMode = ({ loopId, normalMode }: { loopId: string; normalMode: NormalMode | null }) =>
  apiJson<{ loopId: string; normalMode: NormalMode | null }>(`${CPM_BASE}/loops/${encodeURIComponent(loopId)}/normal-mode`, json('PUT', { normalMode }));
