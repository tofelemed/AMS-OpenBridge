/**
 * CHG-326 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-instruments.html, listView): the
 * device list of the Instruments tab. One filter row (search, State, Type, Linked, Export CSV); each dropdown counts its options
 * over the list with the OTHER filters applied, and the state counts live only there (owner Q8). Area and unit come from the
 * plant selector at the top (owner Q7). Columns: Device (tag, Decommissioned, maker and model under it), Type, Protocol, Plant
 * unit, Linked to (each loop a link to its page, the list's address kept), State (code + word, No comm, from file), Since, ›.
 * The whole list is one read; filters and paging are local.
 * CHG-329 (owner change of 18 Dec to decision 10: no side drawers): a row opens the device's own page; the filters and the page
 * ride in the address (dq, dstate, dtype, dlinked, dpage) so "‹ Instruments" returns to the same list.
 * CHG-439 (loop types R02, workstream C H8): Last report, after Since: when the device last reported a real state and how long
 * ago, the ? saying it sends only on a change. Absent while cplm-api does not send the field.
 */
import React, { useMemo } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { InstrumentListItem } from '../../../../api/cpm/instruments';
import { useInstruments } from '../../../../hooks/useLoopTypes';
import { Toggletip } from '../../../../ui/Toggletip';
import { DataTable, type Column } from '../../../../ui/DataTable';
import { Pagination } from '../../../../ui/forms/Pagination';
import { downloadTextFile } from '../../../../utils/csv';
import { EmptyState, QueryError } from '../../shared';
import { useCpmScope } from '../../plantScope';
import { usePlantLocations } from '../../plantLocation';
import { devicePageHref, loopPageHref } from '../registryUrl';
import { useListParams } from '../looptypes/useListParams';
import { DeviceState, LtPill } from '../looptypes/LtParts';
import { fmtWhen } from '../looptypes/ltTime';
import {
  countBy, devicesCsv, deviceTypeWord, filterDevices, inScope, isDecommissioned, LINK_KIND_WORD, STATE_OPTIONS, stateKey,
  unitWord, type DeviceFilters, type StateFilter,
} from './deviceWords';
import { CHANGES_ONLY, CHANGES_ONLY_HELP, hasFreshness, lastReportAt, reportAge } from './freshness';
import './instruments.css';

const PAGE_SIZE = 25;
type LocalFilters = Omit<DeviceFilters, 'only'>;
const LIST_DEFAULTS = { dq: '', dstate: '', dtype: '', dlinked: '', dpage: '1' };
const CLEARED = { dq: '', dstate: '', dtype: '', dlinked: '', dpage: '1' };

const exportName = () => `devices_${new Date().toISOString().slice(0, 10)}.csv`;

export const DeviceList: React.FC<{
  /** A to-do tile's devices (Never reported); null = every device. */
  only?: Set<string> | null;
  /** Clears the to-do tile, from the empty state's "Show all devices". */
  onShowAll?: () => void;
  /** Opens the import dialog from the empty catalogue (administrators only; absent = no action). */
  onImport?: () => void;
}> = ({ only = null, onShowAll, onImport }) => {
  const list = useInstruments();
  const scope = useCpmScope();
  const units = usePlantLocations().data?.units;
  const [u, update, params] = useListParams(LIST_DEFAULTS);
  const navigate = useNavigate();
  const f: LocalFilters = useMemo(() => ({
    q: u.dq, state: u.dstate as StateFilter, type: u.dtype, linked: (u.dlinked === 'yes' || u.dlinked === 'no' ? u.dlinked : '') as LocalFilters['linked'],
  }), [u.dq, u.dstate, u.dtype, u.dlinked]);
  const page = Math.max(1, Number(u.dpage) || 1);

  const items = useMemo(() => list.data ?? [], [list.data]);
  const scoped = useMemo(() => items.filter(i => inScope(i.device, scope)), [items, scope]);
  const filters: DeviceFilters = useMemo(() => ({ ...f, only }), [f, only]);
  const rows = useMemo(() => filterDevices(scoped, filters), [scoped, filters]);
  const stateCounts = useMemo(() => countBy(filterDevices(scoped, filters, 'state'), i => stateKey(i.health)), [scoped, filters]);
  const typeCounts = useMemo(() => countBy(filterDevices(scoped, filters, 'type'), i => deviceTypeWord(i.device.deviceTypeCode)), [scoped, filters]);
  const linkCounts = useMemo(() => countBy(filterDevices(scoped, filters, 'linked'), i => (i.links.length > 0 ? 'yes' : 'no')), [scoped, filters]);

  // A filter starts the list at page 1; a page past the end (a narrower plant scope) shows the last one.

  const pageCount = Math.max(1, Math.ceil(rows.length / PAGE_SIZE));
  const current = Math.min(page, pageCount);
  const shown = rows.slice((current - 1) * PAGE_SIZE, current * PAGE_SIZE);
  const set = (patch: Partial<LocalFilters>) => update({
    ...(patch.q !== undefined ? { dq: patch.q } : {}), ...(patch.state !== undefined ? { dstate: patch.state } : {}),
    ...(patch.type !== undefined ? { dtype: patch.type } : {}), ...(patch.linked !== undefined ? { dlinked: patch.linked } : {}), dpage: '1',
  });
  const narrowed = !!(f.q || f.state || f.type || f.linked || only);
  const showAll = () => { update(CLEARED); onShowAll?.(); };

  const typeOptions = useMemo(() => {
    const entries = [...typeCounts.entries()].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]));
    if (f.type && !typeCounts.has(f.type)) entries.push([f.type, 0]);
    return entries;
  }, [typeCounts, f.type]);

  const columns: Array<Column<InstrumentListItem>> = [
    {
      key: 'device', header: 'Device',
      cell: i => (
        <>
          <span className="cpm-reg-tagline">
            <strong>{i.device.tagName}</strong>
            {isDecommissioned(i.device.lifecycleStatus) && <LtPill tone="muted" glyph="⊘">Decommissioned</LtPill>}
          </span>
          {(i.device.manufacturerName || i.device.modelNumber) && (
            <span className="cpm-reg-desc">{[i.device.manufacturerName, i.device.modelNumber].filter(Boolean).join(' ')}</span>
          )}
        </>
      ),
    },
    { key: 'type', header: 'Type', cell: i => deviceTypeWord(i.device.deviceTypeCode) },
    { key: 'protocol', header: 'Protocol', cell: i => i.device.protocol || '—' },
    { key: 'unit', header: 'Plant unit', cell: i => unitWord(i.device.unitId, units) },
    {
      key: 'links', header: 'Linked to',
      cell: i => (i.links.length === 0
        ? <span className="lt-muted">Not linked</span>
        : (
          <span className="in-links">
            {i.links.map(l => (
              <span key={l.linkId} className="lt-line">
                <Link to={loopPageHref(l.loopId, params)} className="lt-link"
                  onClick={e => e.stopPropagation()} onKeyDown={e => e.stopPropagation()}>{l.loopId}</Link>
                {` · ${l.signalRole}`}
                {l.linkKind !== 'PRIMARY' && l.linkKind !== 'VALVE_POSITIONER' && ` · ${LINK_KIND_WORD[l.linkKind].toLowerCase()}`}
              </span>
            ))}
          </span>
        )),
    },
    { key: 'state', header: 'State', cell: i => <DeviceState health={i.health} /> },
    { key: 'since', header: 'Since', cell: i => <span className="cpm-nowrap">{fmtWhen(i.health?.stateSince)}</span> },
    ...(items.some(i => hasFreshness(i.health)) ? [{
      key: 'report', label: 'Last report',
      header: (
        <span className="cpm-title-row">
          Last report
          <Toggletip variant="how-to" label="Last report"><p>{`${CHANGES_ONLY}: ${CHANGES_ONLY_HELP}`}</p></Toggletip>
        </span>
      ),
      cell: (i: InstrumentListItem) => (
        <>
          <span className="cpm-nowrap">{fmtWhen(lastReportAt(i.health))}</span>
          {reportAge(i.health) && <span className="lt-sub">{reportAge(i.health)}</span>}
        </>
      ),
    }] : []),
    { key: 'open', header: <span className="ui-sr">Open the device</span>, cell: () => <span className="cpm-reg-chev" aria-hidden>{'›'}</span> },
  ];

  return (
    <>
      <div className="cpm-compact cpm-reg-filters in-filters" role="group" aria-label="Device filters">
        <input className="cpm-input" type="search" aria-label="Find device" placeholder="Search tag, model or loop"
          value={f.q} onChange={e => set({ q: e.target.value })} />
        <select className="cpm-select" aria-label="State" value={f.state} onChange={e => set({ state: e.target.value as StateFilter })}>
          {STATE_OPTIONS.map(([v, label]) => (
            <option key={v || 'all'} value={v}>{v ? `${label} (${stateCounts.get(v as Exclude<StateFilter, ''>) ?? 0})` : label}</option>
          ))}
        </select>
        <select className="cpm-select" aria-label="Type" value={f.type} onChange={e => set({ type: e.target.value })}>
          <option value="">All types</option>
          {typeOptions.map(([t, n]) => <option key={t} value={t}>{`${t} (${n})`}</option>)}
        </select>
        <select className="cpm-select" aria-label="Linked" value={f.linked} onChange={e => set({ linked: e.target.value as LocalFilters['linked'] })}>
          <option value="">Linked or not</option>
          <option value="yes">{`Linked to a loop (${linkCounts.get('yes') ?? 0})`}</option>
          <option value="no">{`Not linked (${linkCounts.get('no') ?? 0})`}</option>
        </select>
        <ObcButton variant="normal" disabled={rows.length === 0} onClick={() => downloadTextFile(exportName(), devicesCsv(rows, units))}>
          Export CSV
        </ObcButton>
      </div>
      {list.isLoading && <EmptyState title="Loading devices…" />}
      {list.isError && <QueryError title="Devices unavailable" error={list.error} retry={() => void list.refetch()} />}
      {list.isSuccess && items.length === 0 && (
        <EmptyState title="No devices yet" copy="Import the device list exported from Instrumental."
          action={onImport ? { label: 'Import device list', onClick: onImport } : undefined} />
      )}
      {items.length > 0 && rows.length === 0 && (
        <EmptyState title={f.q ? `No device matches “${f.q}”` : 'No device matches these filters and plant scope'}
          action={narrowed ? { label: 'Show all devices', onClick: showAll } : undefined} />
      )}
      {shown.length > 0 && (
        <div className="cpm-reg-list">
          <DataTable caption="Devices" columns={columns} rows={shown} rowKey={i => i.device.tagKey}
            onSelect={i => navigate(devicePageHref(i.device.tagName, params))} />
        </div>
      )}
      {pageCount > 1 && (
        <div className="cpm-events-pager">
          <Pagination page={current} pageCount={pageCount} onChange={p => update({ dpage: String(p) })} label="Device pages" />
        </div>
      )}
    </>
  );
};

export default DeviceList;
