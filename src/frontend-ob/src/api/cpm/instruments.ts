/**
 * CHG-311 (loop types Phase 6A): the instrument client (cplm-api CpmInstrumentsController, design
 * docs/next-release/loop-types-h1-design.md): the device list from Instrumental, its import, the loop signal → device links,
 * suggestions, the device dropdown and the coverage to-do list. Reading needs analytics.view; every change needs an Admin or
 * SuperAdmin (403 with a plain sentence otherwise).
 */
import { apiJson } from '../apiFetch';
import { CPM_BASE } from './base';

const BASE = `${CPM_BASE}/instruments`;

export type Ne107 = 'OK' | 'F' | 'C' | 'S' | 'M';
export type LinkKind = 'PRIMARY' | 'VALVE_POSITIONER' | 'REDUNDANT' | 'COMPENSATION' | 'DEPENDENCY';

export interface InstrumentRecord {
  tagKey: string;
  tagName: string;
  deviceId?: string | null;
  deviceTypeCode?: string | null;
  manufacturerName?: string | null;
  modelNumber?: string | null;
  protocol?: string | null;
  areaId?: string | null;
  unitId?: string | null;
  lifecycleStatus?: string | null;
  importedHealth?: string | null;
  importedHealthAt?: string | null;
}

/** The device's state as CPA knows it; null = never reported and nothing imported ("Not checked"). */
export interface InstrumentHealth {
  state?: Ne107 | null;
  stateSince?: string | null;
  /** PRM (a live message) or IMPORT (from the device list file). */
  stateSource?: string | null;
  noComm: boolean;
  noCommSince?: string | null;
  faultCode?: string | null;
  faultDescription?: string | null;
  faultCause?: string | null;
  faultRemedy?: string | null;
  firstSeenAt?: string | null;
  lastReceivedAt?: string | null;
}

export interface InstrumentLinkRef { linkId: string; loopId: string; signalRole: string; linkKind: LinkKind }

export interface InstrumentListItem {
  device: InstrumentRecord;
  inLastImport: boolean;
  health?: InstrumentHealth | null;
  links: InstrumentLinkRef[];
}

export interface InstrumentLink {
  linkId: string;
  loopId: string;
  signalRole: string;
  tagKey: string;
  linkKind: LinkKind;
  validFrom: string;
  validTo?: string | null;
  origin: string;
  note?: string | null;
  createdBy: string;
  createdAt: string;
  endedBy?: string | null;
  endedAt?: string | null;
}

export interface PrmHistoryRow {
  observationId: string;
  observedAt?: string | null;
  receivedAt: string;
  state?: Ne107 | null;
  commLoss: boolean;
  faultCode?: string | null;
  faultDescription?: string | null;
}

export interface CatalogueHistoryRow { historyId: number; action: string; changes: string; importId?: string | null; actor: string; at: string }

export interface LoopGap { loopId: string; displayName?: string | null; unit?: string | null; missing: string[] }
export interface SilentDevice { tagKey: string; tagName: string; deviceTypeCode?: string | null; areaId?: string | null; unitId?: string | null; linked: boolean; importedState?: string | null }
export interface UnknownTag {
  tagKey: string; tagName?: string | null; deviceType?: string | null; state?: Ne107 | null; noComm: boolean;
  firstSeenAt?: string | null; lastReceivedAt?: string | null; messages: number;
}
export interface CoverageReport {
  loops: number; devices: number; loopsWithoutDevice: LoopGap[]; devicesNeverReported: SilentDevice[]; unknownTags: UnknownTag[];
}

export type ImportOutcome = 'NEW' | 'CHANGED' | 'UNCHANGED' | 'DECOMMISSIONED' | 'REJECTED';
export interface PlannedRow {
  line: number; tagName?: string | null; tagKey?: string | null; outcome: ImportOutcome; reason?: string | null;
  changes: Record<string, { from?: string | null; to?: string | null }>; warnings: string[]; record?: InstrumentRecord | null;
}
export interface ImportCounts { new: number; changed: number; unchanged: number; decommissioned: number; rejected: number; notInFile: number }
export interface ImportPlan { counts: ImportCounts; rows: PlannedRow[]; notInFile: string[]; missingColumns: string[]; ignoredColumns: string[] }
export interface ImportResult { importId?: string | null; applied: boolean; plan: ImportPlan }

export interface InstrumentSuggestion {
  signalRole: string; kind: LinkKind; tagKey: string; tagName: string; deviceTypeCode?: string | null; unitId?: string | null;
  reason: string; twinValve: boolean;
}

export interface CreateLinkRequest {
  signalRole: string; tagName: string; kind?: LinkKind | null; validFrom?: string | null; note?: string | null; fromSuggestion?: boolean;
}

const post = (body: unknown): RequestInit => ({ method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body ?? {}) });
const enc = encodeURIComponent;

/** The server pages at 1000; the whole list is read (a plant has hundreds of devices) so filters and counts are local. */
export async function listAllInstruments(): Promise<InstrumentListItem[]> {
  const all: InstrumentListItem[] = [];
  for (let offset = 0; offset < 20_000; offset += 1000) {
    const page = await apiJson<{ total: number; count: number; instruments: InstrumentListItem[] }>(`${BASE}?limit=1000&offset=${offset}`);
    all.push(...page.instruments);
    if (all.length >= page.total || page.count === 0) break;
  }
  return all;
}

export const getInstrument = (tag: string) =>
  apiJson<{ device: InstrumentListItem; links: InstrumentLink[] }>(`${BASE}/${enc(tag)}`);
export const getInstrumentHistory = (tag: string) =>
  apiJson<{ tag: string; count: number; history: CatalogueHistoryRow[] }>(`${BASE}/${enc(tag)}/history`).then(r => r.history);
export const getHealthHistory = (tag: string, limit = 50) =>
  apiJson<{ tag: string; count: number; rows: PrmHistoryRow[] }>(`${BASE}/${enc(tag)}/health-history?limit=${limit}`).then(r => r.rows);
export const getCoverage = () => apiJson<CoverageReport>(`${BASE}/coverage`);

/** Dry run (changes nothing) or apply of the Instrumental device export, sent as the file's text. */
export const importDevices = ({ csv, fileName, apply }: { csv: string; fileName: string; apply: boolean }) =>
  apiJson<ImportResult>(`${BASE}/import/${apply ? 'apply' : 'dry-run'}`, {
    method: 'POST', headers: { 'Content-Type': 'text/csv', 'X-File-Name': fileName }, body: csv,
  });

export const getDeviceOptions = ({ loopId, signalRole, kind, q }: { loopId: string; signalRole: string; kind?: LinkKind; q?: string }) => {
  const p = new URLSearchParams({ loopId, signalRole, limit: '50' });
  if (kind) p.set('kind', kind);
  if (q) p.set('q', q);
  return apiJson<{ devices: InstrumentRecord[] }>(`${BASE}/options?${p}`).then(r => r.devices);
};
export const getLoopLinks = (loopId: string) =>
  apiJson<{ loopId: string; links: InstrumentLink[] }>(`${BASE}/loops/${enc(loopId)}/links?includeEnded=true`).then(r => r.links);
export const getLoopSuggestions = (loopId: string) =>
  apiJson<{ loopId: string; suggestions: InstrumentSuggestion[] }>(`${BASE}/loops/${enc(loopId)}/suggestions`).then(r => r.suggestions);
export const createLink = ({ loopId, req }: { loopId: string; req: CreateLinkRequest }) =>
  apiJson<{ link: InstrumentLink; ended?: InstrumentLink | null }>(`${BASE}/loops/${enc(loopId)}/links`, post(req));
export const endLink = ({ linkId, validTo, note }: { linkId: string; validTo?: string | null; note?: string | null }) =>
  apiJson<InstrumentLink>(`${BASE}/links/${enc(linkId)}/end`, post({ validTo: validTo ?? null, note: note ?? null }));
