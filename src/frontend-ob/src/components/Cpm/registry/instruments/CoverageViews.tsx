/**
 * CHG-326 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-instruments.html, unknownView and
 * nodevView): two of the Instruments tab's to-do views, each with "‹ All devices" back to the list. Tags not in the list: what
 * the devices reported although the device list does not have them. Loops without a device: each loop's missing PV device or
 * valve positioner and "Link devices", which opens the loop's page on the Edit loop dialog's Signals tab; scoped by the plant
 * selector's unit, 25 a page. The sample's "Suggested" column needs one suggestions read per loop, so it is left out here.
 * CHG-450 (UI cleanup, owner review 21 Dec): no ? beside the titles; the loop cell is the tag only (the name on hover); "Link
 * devices" opens the loop's page on its Link device dialog (?link=PV, or ?link=VP when only the valve positioner is missing).
 */
import React, { useEffect, useMemo, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { LoopGap, UnknownTag } from '../../../../api/cpm/instruments';
import { DataTable, type Column } from '../../../../ui/DataTable';
import { Pagination } from '../../../../ui/forms/Pagination';
import { EmptyState } from '../../shared';
import { useCpmScope } from '../../plantScope';
import { loopPageHref } from '../registryUrl';
import { Ne107Chip, NoCommMark } from '../looptypes/LtParts';
import { fmtDay } from '../looptypes/ltTime';
import { deviceTypeWord, gapInScope, missingText } from './deviceWords';
import './instruments.css';

const PAGE_SIZE = 25;

const ViewHead: React.FC<{ title: string; onBack: () => void }> = ({ title, onBack }) => (
  <div className="lt-vhead">
    <span className="in-back"><ObcButton variant="normal" onClick={onBack}>‹ All devices</ObcButton></span>
    <h2>{title}</h2>
  </div>
);

/** A page of rows, with the shared pager when there is more than one page. */
function usePaged<T>(rows: T[], resetKey: string) {
  const [page, setPage] = useState(1);
  useEffect(() => { setPage(1); }, [resetKey]);
  const pageCount = Math.max(1, Math.ceil(rows.length / PAGE_SIZE));
  const current = Math.min(page, pageCount);
  return { shown: rows.slice((current - 1) * PAGE_SIZE, current * PAGE_SIZE), current, pageCount, setPage };
}

export const UnknownTagsView: React.FC<{ tags: UnknownTag[]; onBack: () => void }> = ({ tags, onBack }) => {
  const { shown, current, pageCount, setPage } = usePaged(tags, String(tags.length));
  const columns: Array<Column<UnknownTag>> = [
    { key: 'tag', header: 'Tag as reported', cell: u => <strong>{u.tagName || u.tagKey}</strong> },
    { key: 'type', header: 'Type', cell: u => deviceTypeWord(u.deviceType) },
    {
      key: 'state', header: 'Last state',
      cell: u => <span className="lt-state"><Ne107Chip state={u.state ?? null} />{u.noComm && <NoCommMark since={u.lastReceivedAt} />}</span>,
    },
    { key: 'messages', header: 'Messages', cell: u => u.messages },
    { key: 'first', header: 'First seen', cell: u => <span className="cpm-nowrap">{fmtDay(u.firstSeenAt)}</span> },
    { key: 'last', header: 'Last seen', cell: u => <span className="cpm-nowrap">{fmtDay(u.lastReceivedAt)}</span> },
  ];
  return (
    <>
      <ViewHead title="Tags not in the list" onBack={onBack} />
      {tags.length === 0
        ? <EmptyState title="Every reporting device is in the list" action={{ label: 'All devices', onClick: onBack }} />
        : (
          <div className="cpm-reg-list in-list--plain">
            <DataTable caption="Tags not in the list" columns={columns} rows={shown} rowKey={u => u.tagKey} />
          </div>
        )}
      {pageCount > 1 && (
        <div className="cpm-events-pager"><Pagination page={current} pageCount={pageCount} onChange={setPage} label="Tag pages" /></div>
      )}
    </>
  );
};

/** The loop's page with the Edit loop dialog open on Signals, the list's address kept (a structure's missing signal). */
export const linkDevicesHref = (loopId: string, params: URLSearchParams): string => {
  const q = new URLSearchParams(params);
  q.set('edit', 'signals');
  return loopPageHref(loopId, q);
};

/** CHG-450: the loop's page with its Link device dialog open on one signal row (PV, OP, VP ...), the list's address kept. */
export const linkDeviceHref = (loopId: string, params: URLSearchParams, signal: string): string => {
  const q = new URLSearchParams(params);
  q.delete('edit');
  q.set('link', signal);
  return loopPageHref(loopId, q);
};

/** The row a loop without a device links first: the PV device when it is missing, else the valve positioner. */
const gapSignal = (g: LoopGap): string => (g.missing.includes('VALVE') && !g.missing.includes('PV') ? 'VP' : 'PV');

export const LoopsWithoutDeviceView: React.FC<{ gaps: LoopGap[]; onBack: () => void }> = ({ gaps, onBack }) => {
  const scope = useCpmScope();
  const [params] = useSearchParams();
  const rows = useMemo(() => gaps.filter(g => gapInScope(g, scope)), [gaps, scope]);
  const { shown, current, pageCount, setPage } = usePaged(rows, `${scope.unit}|${rows.length}`);
  const columns: Array<Column<LoopGap>> = [
    {
      key: 'loop', header: 'Loop',
      cell: g => <strong title={g.displayName && g.displayName !== g.loopId ? g.displayName : undefined}>{g.loopId}</strong>,
    },
    { key: 'missing', header: 'Missing', cell: g => missingText(g.missing) },
    {
      key: 'link', header: <span className="ui-sr">Link devices</span>,
      cell: g => <Link className="lt-link cpm-nowrap" to={linkDeviceHref(g.loopId, params, gapSignal(g))}>Link devices</Link>,
    },
  ];
  return (
    <>
      <ViewHead title="Loops without a device" onBack={onBack} />
      {rows.length === 0
        ? <EmptyState title={scope.unit ? 'Every loop in this unit has its devices' : 'Every loop has its devices'}
          action={{ label: 'All devices', onClick: onBack }} />
        : (
          <div className="cpm-reg-list">
            <DataTable caption="Loops without a device" columns={columns} rows={shown} rowKey={g => g.loopId} />
          </div>
        )}
      {pageCount > 1 && (
        <div className="cpm-events-pager"><Pagination page={current} pageCount={pageCount} onChange={setPage} label="Loop pages" /></div>
      )}
    </>
  );
};
