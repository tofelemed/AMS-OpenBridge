'use client';

/**
 * CHG-318 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-structures.html): Loop Registry's
 * Structures tab. A notice when structures wait for a second person ("Show them" filters to them); one filter row (search, the
 * structure kind and the status, each with its count, Export CSV); the list: the structure ("TIC10101 → TIC10102" over its
 * kind), its loops with their roles, the status, the period and the last change. Within the plant selector's scope: a structure
 * shows when one of its loops is in it. One read of every structure.
 * CHG-329 (owner change of 18 Dec to decision 10: no side drawers): a row opens the structure's own page; the filters and the
 * page ride in the address (sq, skind, sstatus, spage) so "‹ Structures" returns to the same list.
 * CHG-382 (loop types Phase 6B round 2b): a waiting ratio, split range, override or feedforward says under its status whether it
 * can be confirmed ("Ready" / "! 2 missing", what is missing in the tooltip).
 * CHG-452 (UI cleanup Phase 4): Name · Type · Status · From. The Loops column (the ids are the name) and Last change (the page's
 * History; still in the CSV) are gone; a waiting row's one pill says "Ready to confirm" or "! 2 missing"; a shorter notice.
 */
import React, { useMemo } from 'react';
import { useNavigate } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { CpmLoop } from '../../../../api/cpmApi';
import type { ControlStructure } from '../../../../api/cpm/structures';
import { useStructureReadiness, useStructures } from '../../../../hooks/useLoopTypes';
import { useAuthStore } from '../../../../store/authStore';
import { DataTable, type Column } from '../../../../ui/DataTable';
import { Pagination } from '../../../../ui/forms/Pagination';
import { downloadTextFile } from '../../../../utils/csv';
import { EmptyState, QueryError } from '../../shared';
import { useCpmScope } from '../../plantScope';
import { structurePageHref } from '../registryUrl';
import { useListParams } from '../looptypes/useListParams';
import { LtPill } from '../looptypes/LtParts';
import { fmtDay } from '../looptypes/ltTime';
import { StructureFormDialog } from './StructureFormDialog';
import { StructureImportDialog } from './StructureImportDialog';
import { readinessSummary } from './ReadinessList';
import { KINDS, KIND_WORD, isElevated, kindWord, roleShort, statusOf, structureTitle, STATUS_WORD, type StatusKey } from './structureWords';

const PAGE_SIZE = 25;
const LIST_DEFAULTS = { sq: '', skind: '', sstatus: 'NOW', spage: '1' };
type StatusFilter = 'NOW' | 'WAIT' | 'OK' | 'END' | 'ALL';
const STATUS_OPTIONS: Array<[StatusFilter, string]> = [['NOW', 'In use or waiting'], ['WAIT', 'Waiting for confirmation'], ['OK', 'Confirmed'], ['END', 'Ended'], ['ALL', 'All']];
const inStatus = (k: StatusKey, f: StatusFilter) =>
  f === 'ALL' || (f === 'NOW' ? k === 'WAIT' || k === 'OK' : f === 'END' ? k === 'END' || k === 'REJ' : k === f);

export const STATUS_PILL: Record<StatusKey, React.ReactNode> = {
  OK: <LtPill>Confirmed</LtPill>,
  WAIT: <LtPill tone="warn" glyph="!">Waiting</LtPill>,
  END: <LtPill tone="muted" glyph="⊘">Ended</LtPill>,
  REJ: <LtPill tone="muted" glyph="✕">Rejected</LtPill>,
};

const READY_PILL = <LtPill tone="info" title="Waiting for confirmation">Ready to confirm</LtPill>;

/**
 * CHG-382 / CHG-452: a waiting ratio, split range, override or feedforward's one status pill: "Ready to confirm" or "! 2 missing",
 * the missing sentences in the tooltip ("Waiting" until it is read). Rendered for the rows of the shown page only (at most 25):
 * cplm-api has no list read of readiness, so each such row is one cached read (a cascade is always ready and never asks).
 */
export const ReadyMark: React.FC<{ structureId: string }> = ({ structureId }) => {
  const readiness = useStructureReadiness(structureId).data;
  if (!readiness) return <>{STATUS_PILL.WAIT}</>;
  if (readiness.items.length === 0 || readiness.ready) return READY_PILL;
  const missing = readiness.items.filter(i => i.state === 'MISSING' && !i.optional);
  const title = [readinessSummary(readiness), ...missing.map(i => i.detail ?? `${i.label} is missing.`)].join(' ');
  return <LtPill tone="warn" glyph="!" title={title}>{`${missing.length} missing`}</LtPill>;
};

/** One pill: Confirmed / Ended / Rejected, or for a waiting structure whether it can be confirmed. */
const StatusCell: React.FC<{ s: ControlStructure }> = ({ s }) => {
  const k = statusOf(s);
  if (k !== 'WAIT') return <>{STATUS_PILL[k]}</>;
  return s.kind === 'CASCADE' ? READY_PILL : <ReadyMark structureId={s.structureId} />;
};

/** "Confirmed by admin, 2 Dec" from the structure's own fields. */
export function lastChange(s: ControlStructure): string {
  const [who, when, what] = s.retiredAt ? [s.retiredBy, s.retiredAt, s.confirmedAt ? 'Ended' : 'Rejected']
    : s.confirmedAt ? [s.confirmedBy, s.confirmedAt, 'Confirmed'] : [s.updatedBy ?? s.createdBy, s.updatedAt, s.updatedAt !== s.createdAt ? 'Changed' : 'Proposed'];
  return `${what} by ${who ?? 'unknown'}, ${fmtDay(when)}`;
}

export const StructuresTab: React.FC<{
  loops: CpmLoop[];
  addOpen: boolean;
  /** The tab's own buttons, shown at the end of its filter row. */
  actions?: React.ReactNode;
  importOpen: boolean;
  onDialogClose: () => void;
}> = ({ loops, addOpen, importOpen, onDialogClose, actions }) => {
  const [u, update, params] = useListParams(LIST_DEFAULTS);
  const navigate = useNavigate();
  const scope = useCpmScope();
  const user = useAuthStore(s => s.user);
  const viewer = useMemo(() => (user ? { username: user.username, role: user.role } : null), [user]);
  const elevated = isElevated(viewer);
  const { data, isLoading, isError, error, refetch } = useStructures();
  const q = u.sq;
  const kind = u.skind;
  const status: StatusFilter = STATUS_OPTIONS.some(([v]) => v === u.sstatus) ? u.sstatus as StatusFilter : 'NOW';
  const page = Math.max(1, Number(u.spage) || 1);
  const openPage = (id: string) => navigate(structurePageHref(id, params));

  const inScope = useMemo(() => {
    const byId = new Map(loops.map(l => [l.loopId.toUpperCase(), l]));
    return (data ?? []).filter(s => !scope.active || s.members.some(m => { const l = byId.get(m.loopId.toUpperCase()); return !!l && scope.matches(l); }));
  }, [data, loops, scope]);
  const search = (s: ControlStructure) => !q.trim() || `${structureTitle(s)} ${kindWord(s.kind)} ${s.name}`.toLowerCase().includes(q.trim().toLowerCase());
  const byStatus = inScope.filter(s => inStatus(statusOf(s), status) && search(s));
  const rows = byStatus.filter(s => !kind || s.kind === kind);
  const waiting = inScope.filter(s => statusOf(s) === 'WAIT').length;
  const pageCount = Math.max(1, Math.ceil(rows.length / PAGE_SIZE));
  const current = Math.min(page, pageCount);
  const filter = (patch: Partial<typeof LIST_DEFAULTS>) => update({ ...patch, spage: '1' });
  const pageRows = rows.slice((current - 1) * PAGE_SIZE, current * PAGE_SIZE);

  const columns: Array<Column<ControlStructure>> = [
    { key: 'structure', header: 'Name', cell: s => <strong title={s.name || undefined}>{structureTitle(s)}</strong> },
    { key: 'type', header: 'Type', cell: s => kindWord(s.kind) },
    { key: 'status', header: 'Status', cell: s => <StatusCell s={s} /> },
    { key: 'valid', header: 'From', cell: s => <span className="lt-nowrap">{fmtDay(s.validFrom)}</span> },
    { key: 'open', header: <span className="ui-sr">Open the structure</span>, cell: () => <span className="cpm-reg-chev" aria-hidden>{'›'}</span> },
  ];
  const exportCsv = () => downloadTextFile('structures.csv', ['structure,type,loops,status,valid_from,valid_to,last_change',
    ...rows.map(s => [structureTitle(s), kindWord(s.kind), s.members.map(m => `${m.loopId} ${roleShort(s.kind, m.role)}`).join('; '),
      STATUS_WORD[statusOf(s)], s.validFrom.slice(0, 10), s.validTo?.slice(0, 10) ?? '', lastChange(s)]
      .map(v => `"${String(v).replace(/"/g, '""')}"`).join(','))].join('\n'));

  return (
    <>
      {waiting > 0 && (
        <div className="lt-notice" role="status">
          <span className="lt-notice__mark" aria-hidden>!</span>
          <span><b>{waiting}</b> waiting for confirmation</span>
          <ObcButton variant="normal" onClick={() => filter({ sstatus: 'WAIT', skind: '' })}>Show</ObcButton>
        </div>
      )}
      <section className="cpm-surface cpm-reg-card" aria-label="Structures">
        <div className="cpm-compact cpm-reg-filters" role="group" aria-label="Structure filters">
          <input className="cpm-input" type="search" aria-label="Find structure" placeholder="Search loop or structure" value={q} onChange={e => filter({ sq: e.target.value })} />
          <select className="cpm-select" aria-label="Structure" value={kind} onChange={e => filter({ skind: e.target.value })}>
            <option value="">All structures</option>
            {KINDS.map(k => <option key={k} value={k}>{KIND_WORD[k]} ({byStatus.filter(s => s.kind === k).length})</option>)}
          </select>
          <select className="cpm-select" aria-label="Status" value={status} onChange={e => filter({ sstatus: e.target.value })}>
            {STATUS_OPTIONS.map(([v, t]) => <option key={v} value={v}>{t} ({inScope.filter(s => inStatus(statusOf(s), v) && search(s) && (!kind || s.kind === kind)).length})</option>)}
          </select>
          <ObcButton variant="normal" onClick={exportCsv}>Export CSV</ObcButton>
          {actions && <span className="lt-row-end">{actions}</span>}
        </div>
        {isLoading && <EmptyState title="Loading structures…" />}
        {isError && <QueryError title="Structures unavailable" error={error} retry={() => void refetch()} />}
        {data && rows.length === 0 && (
          <EmptyState title={inScope.length === 0 ? 'No structures yet' : 'No structure matches these filters'}
            action={inScope.length > 0 ? { label: 'Show all structures', onClick: () => filter({ sq: '', skind: '', sstatus: 'ALL' }) } : undefined} />
        )}
        {rows.length > 0 && (
          <div className="cpm-reg-list lt-structures">
            <DataTable caption="Structures" columns={columns} rows={pageRows}
              rowKey={s => s.structureId} onSelect={s => openPage(s.structureId)} />
          </div>
        )}
        {pageCount > 1 && <div className="cpm-events-pager"><Pagination page={current} pageCount={pageCount} onChange={p => update({ spage: String(p) })} label="Structure pages" /></div>}
      </section>

      {addOpen && (
        <StructureFormDialog loops={loops} elevated={elevated} onClose={onDialogClose}
          onDone={s => { onDialogClose(); openPage(s.structureId); }} />
      )}
      {importOpen && <StructureImportDialog loops={loops} existing={data ?? []} elevated={elevated} onClose={onDialogClose} />}
    </>
  );
};

export default StructuresTab;
