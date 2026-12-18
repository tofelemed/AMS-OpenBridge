/**
 * CHG-315 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-instruments.html): the device
 * words and the pure rules of the Instruments tab. NE107 state as code + word (owner Q9: OK is a plain check, never green);
 * "No comm" keeps the last real state; never reported = "Not checked". Area and unit come from the plant selector at the top
 * (owner Q7): Instrumental's ids ("AREA-100", "U-104", "1001") are matched to the plant model by their number.
 */
import type { ImportOutcome, InstrumentHealth, InstrumentListItem, LinkKind, Ne107, PlannedRow } from '../../../../api/cpm/instruments';

export const NE107_WORD: Record<Exclude<Ne107, 'OK'>, string> = {
  F: 'Failure', C: 'Function check', S: 'Out of specification', M: 'Maintenance request',
};

export type StateFilter = '' | Ne107 | 'NO_COMM' | 'NOT_CHECKED';

/** The State filter's key, the server's rule (InstrumentCatalogueStore.StateWord): No comm wins over the kept state. */
export function stateKey(h: InstrumentHealth | null | undefined): Exclude<StateFilter, ''> {
  if (!h || (!h.state && !h.noComm)) return 'NOT_CHECKED';
  if (h.noComm) return 'NO_COMM';
  return h.state!;
}

export const STATE_OPTIONS: Array<[StateFilter, string]> = [
  ['', 'All states'], ['OK', 'OK'], ['F', 'Failure'], ['C', 'Function check'], ['S', 'Out of specification'],
  ['M', 'Maintenance request'], ['NO_COMM', 'No comm'], ['NOT_CHECKED', 'Not checked'],
];

/** "Flow Transmitter" → "Flow", "Valve Positioner" → "Valve positioner"; the export has six types. */
export function deviceTypeWord(code: string | null | undefined): string {
  const c = (code ?? '').toLowerCase();
  if (!c.trim()) return 'Unknown type';
  if (c.includes('position') || c.includes('valve')) return 'Valve positioner';
  if (c.includes('safety')) return 'Safety transmitter';
  if (c.includes('flow')) return 'Flow';
  if (c.includes('press')) return 'Pressure';
  if (c.includes('temp')) return 'Temperature';
  if (c.includes('level')) return 'Level';
  return code!.trim();
}

/** The device line under a device page's title: "Pressure transmitter · Rosemount 2088 · HART". */
export function deviceLine(d: { deviceTypeCode?: string | null; manufacturerName?: string | null; modelNumber?: string | null; protocol?: string | null }): string {
  const t = deviceTypeWord(d.deviceTypeCode);
  const type = t === 'Valve positioner' || t === 'Unknown type' || t.endsWith('transmitter') ? t : `${t} transmitter`;
  const model = [d.manufacturerName, d.modelNumber].filter(Boolean).join(' ');
  return [type, model, d.protocol].filter(Boolean).join(' · ');
}

export const LINK_KIND_WORD: Record<LinkKind, string> = {
  PRIMARY: 'Main device', VALVE_POSITIONER: 'Valve positioner', REDUNDANT: 'Spare', COMPENSATION: 'Compensation', DEPENDENCY: 'Dependency',
};

export const isDecommissioned = (lifecycle: string | null | undefined): boolean => (lifecycle ?? '').trim().toUpperCase() === 'DECOMMISSIONED';

/** The first run of digits ("U-104" → "104", "u1001_polymerization" → "1001"); null when there is none. */
export function numberOf(s: string | null | undefined): string | null {
  const m = /\d+/.exec(s ?? '');
  return m ? m[0].replace(/^0+(?=\d)/, '') : null;
}

/** Whether a device sits in the plant selector's area and unit (matched by number; no scope = every device). */
export function inScope(d: { areaId?: string | null; unitId?: string | null }, scope: { area: string; unit: string }): boolean {
  const same = (id: string | null | undefined, slug: string) => {
    const a = numberOf(id); const b = numberOf(slug);
    return !!a && !!b && a === b;
  };
  if (scope.unit) return same(d.unitId, scope.unit);
  if (scope.area) return same(d.areaId, scope.area);
  return true;
}

export interface NamedUnit { contextualPath: string; name: string }

/** The unit by its plant-model name ("1001 · Polymerization Reactor 1") when its number matches one; else the id as written. */
export function unitWord(unitId: string | null | undefined, units: NamedUnit[] | undefined): string {
  const id = (unitId ?? '').trim();
  if (!id || id.toLowerCase() === 'unassigned') return 'Unassigned';
  const n = numberOf(id);
  const hit = n ? units?.find(u => numberOf(u.contextualPath.split('/').pop()) === n) : undefined;
  return hit ? hit.name : id;
}

export interface DeviceFilters { q: string; state: StateFilter; type: string; linked: '' | 'yes' | 'no'; only?: Set<string> | null }

const text = (i: InstrumentListItem) => [i.device.tagName, i.device.tagKey, i.device.manufacturerName, i.device.modelNumber,
  ...i.links.map(l => l.loopId)].filter(Boolean).join(' ').toLowerCase();

/** The list as filtered; `only` is a to-do tile's set of tag keys (Never reported). */
export function filterDevices(items: InstrumentListItem[], f: DeviceFilters, except?: keyof DeviceFilters): InstrumentListItem[] {
  const q = f.q.trim().toLowerCase();
  return items.filter(i => (except === 'q' || !q || text(i).includes(q))
    && (except === 'state' || !f.state || stateKey(i.health) === f.state)
    && (except === 'type' || !f.type || deviceTypeWord(i.device.deviceTypeCode) === f.type)
    && (except === 'linked' || !f.linked || (i.links.length > 0) === (f.linked === 'yes'))
    && (!f.only || f.only.has(i.device.tagKey)));
}

/** Counts per option of one dropdown, over the list with the OTHER filters applied (owner Q8: state counts live here only). */
export function countBy<T extends string>(items: InstrumentListItem[], key: (i: InstrumentListItem) => T): Map<T, number> {
  const m = new Map<T, number>();
  for (const i of items) m.set(key(i), (m.get(key(i)) ?? 0) + 1);
  return m;
}

const FIELD_WORD: Record<string, string> = {
  tag_name: 'Tag', device_id: 'Device id', device_type_code: 'Type', manufacturer_name: 'Maker', model_number: 'Model',
  protocol: 'Protocol', area_id: 'Area', unit_id: 'Unit', lifecycle_status: 'Lifecycle', current_device_health: 'State',
  last_health_update: 'State time',
};

/** An import row's "What changes" in plain words. */
export function changeText(r: PlannedRow): string {
  switch (r.outcome as ImportOutcome) {
    case 'NEW': {
      const d = r.record;
      return `Added: ${[deviceTypeWord(d?.deviceTypeCode), [d?.manufacturerName, d?.modelNumber].filter(Boolean).join(' '), d?.unitId].filter(Boolean).join(' · ')}`;
    }
    case 'CHANGED':
      return Object.entries(r.changes).map(([k, c]) => `${FIELD_WORD[k] ?? k} ${c.from || 'empty'} → ${c.to || 'empty'}`).join('; ');
    case 'DECOMMISSIONED': return 'Decommissioned: kept, cannot be linked';
    case 'REJECTED': return `Row ${r.line}: ${r.reason ?? 'refused'}`;
    default: return 'No change';
  }
}

export const OUTCOMES: Array<{ key: ImportOutcome; word: string; glyph: string; tone: 'warn' | 'muted' | 'info' }> = [
  { key: 'NEW', word: 'New', glyph: '+', tone: 'info' },
  { key: 'CHANGED', word: 'Changed', glyph: '↻', tone: 'warn' },
  { key: 'UNCHANGED', word: 'Unchanged', glyph: '=', tone: 'muted' },
  { key: 'DECOMMISSIONED', word: 'Decommissioned', glyph: '⊘', tone: 'muted' },
  { key: 'REJECTED', word: 'Refused', glyph: '✕', tone: 'warn' },
];

/* ── CHG-325..328 (the Instruments tab): the view in the address, the gap words, a history line, the CSV export ── */

/** The tab's view (?view=): the device list, or one of the three to-do views. */
export type InstrumentView = 'list' | 'nodev' | 'unknown' | 'never';
export function parseView(v: string | null | undefined): InstrumentView {
  return v === 'nodev' || v === 'unknown' || v === 'never' ? v : 'list';
}

const MISSING_WORD: Record<string, string> = { PV: 'PV device', VALVE: 'Valve positioner' };
/** A loop's missing devices: "PV device · Valve positioner". */
export const missingText = (missing: string[]): string => missing.map(m => MISSING_WORD[m] ?? m).join(' · ');

/** A coverage gap in the plant selector's unit (exact unit, any case); no unit chosen = every gap. */
export const gapInScope = (gap: { unit?: string | null }, scope: { unit: string }): boolean =>
  !scope.unit || (gap.unit ?? '').toLowerCase() === scope.unit.toLowerCase();

const FROM_FILE = 'from the device list file';

/** A device-list change in plain words: "model 3051 → 2088, from the device list file". Never throws on odd input. */
export function historyText(row: { action?: string | null; changes?: string | null }): string {
  const action = (row.action ?? '').toUpperCase();
  if (action === 'ADD') return `Added, ${FROM_FILE}`;
  if (action === 'DECOMMISSION') return `Decommissioned, ${FROM_FILE}`;
  if (action === 'NOT_IN_FILE') return 'Not in the last device list file';
  let parsed: unknown = null;
  try { parsed = row.changes ? JSON.parse(row.changes) : null; } catch { parsed = null; }
  const parts = parsed && typeof parsed === 'object' && !Array.isArray(parsed)
    ? Object.entries(parsed as Record<string, unknown>).map(([k, c]) => {
      const v = (c ?? {}) as Record<string, unknown>;
      const from = (v.From ?? v.from ?? '') as string;
      const to = (v.To ?? v.to ?? '') as string;
      return `${(FIELD_WORD[k] ?? k).toLowerCase()} ${from || 'empty'} → ${to || 'empty'}`;
    })
    : [];
  if (parts.length === 0) return action === 'CHANGE' ? `Changed, ${FROM_FILE}` : (action ? action.toLowerCase().replace(/_/g, ' ') : '—');
  return `${parts.join('; ')}, ${FROM_FILE}`;
}

/** A link as the list shows it: "FIC10405 · PV", " · compensation" added for anything but the main device or a positioner. */
export function linkText(l: { loopId: string; signalRole: string; linkKind: LinkKind }): string {
  const extra = l.linkKind === 'PRIMARY' || l.linkKind === 'VALVE_POSITIONER' ? '' : ` · ${LINK_KIND_WORD[l.linkKind].toLowerCase()}`;
  return `${l.loopId} · ${l.signalRole}${extra}`;
}

/** A state in words for the export ("Failure", "No comm", "Not checked"). */
export function stateWord(h: InstrumentHealth | null | undefined): string {
  const k = stateKey(h);
  return STATE_OPTIONS.find(([v]) => v === k)?.[1] ?? k;
}

const csvCell = (v: unknown): string => {
  const s = v == null ? '' : String(v).replace(/\r?\n|\r/g, ' ');
  return /[",]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
};

/** Export CSV of the filtered devices, in the list's words. */
export function devicesCsv(items: InstrumentListItem[], units: NamedUnit[] | undefined): string {
  const head = ['tag', 'type', 'manufacturer', 'model', 'protocol', 'plant_unit', 'linked_to', 'state', 'state_since', 'lifecycle'];
  const rows = items.map(i => [
    i.device.tagName, deviceTypeWord(i.device.deviceTypeCode), i.device.manufacturerName, i.device.modelNumber, i.device.protocol,
    unitWord(i.device.unitId, units), i.links.map(linkText).join('; '), stateWord(i.health), i.health?.stateSince ?? '',
    isDecommissioned(i.device.lifecycleStatus) ? 'Decommissioned' : (i.device.lifecycleStatus ?? ''),
  ].map(csvCell).join(','));
  return [head.join(','), ...rows].join('\n');
}
