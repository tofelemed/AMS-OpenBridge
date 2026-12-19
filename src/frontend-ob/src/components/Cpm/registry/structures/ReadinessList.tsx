/**
 * CHG-381 / CHG-382 (loop types Phase 6B round 2b, cplm-api CHG-358 readiness): "is it ready to confirm?" in plain words. The
 * head says "Ready to confirm" or "! Not ready"; each item is a line: a met one says where its value comes from (a loop's
 * signal "LT_FIC10403 · Wild flow", a member loop, or the structure setting), a missing one its sentence from the server and,
 * when it names a loop's signal, a link that opens that loop's Edit loop on Signals; an optional one (feedforward on / off)
 * is a muted line that never blocks. A cascade is always ready and has no items: nothing shows for it.
 */
import React from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import type { ReadinessItem, StructureReadiness } from '../../../../api/cpm/structures';
import { Toggletip } from '../../../../ui/Toggletip';
import { memberSignalWord } from '../../looptypes/structureTypeWords';
import { linkDevicesHref } from '../instruments/CoverageViews';
import { LtPill } from '../looptypes/LtParts';
import { notReadyText } from './structureWords';

/** Where a met item's value comes from. The controller's own valve position reads "Valve position". */
export function sourceWord(i: Pick<ReadinessItem, 'loopId' | 'signal'>): string {
  if (i.loopId && i.signal) return `${i.loopId} · ${i.signal.toUpperCase() === 'VP' ? 'Valve position' : memberSignalWord(i.signal.toUpperCase())}`;
  if (i.loopId) return `Loop ${i.loopId}`;
  return 'Structure setting';
}

/** "Ready to confirm" / "Not ready: 2 missing" for a list's tooltip and the page head. */
export const readinessSummary = (r: Pick<StructureReadiness, 'ready' | 'items'>): string => notReadyText(r) ?? 'Ready to confirm';

const Item: React.FC<{ item: ReadinessItem; linkable: boolean }> = ({ item, linkable }) => {
  const [params] = useSearchParams();
  if (item.optional) {
    return (
      <li className="lt-ready__item lt-ready__item--optional">
        <span className="lt-ready__mark" aria-hidden>○</span>
        <span>{item.label}</span>
        <span>{item.detail ?? sourceWord(item)}</span>
      </li>
    );
  }
  if (item.state === 'MET') {
    return (
      <li className="lt-ready__item">
        <span className="lt-ready__mark" aria-hidden>✓</span>
        <span>{item.label}</span>
        <span className="lt-sub">{sourceWord(item)}</span>
      </li>
    );
  }
  return (
    <li className="lt-ready__item lt-ready__item--missing">
      <span className="lt-ready__mark" aria-hidden>!</span>
      <span>{item.detail ?? `${item.label} is missing.`}</span>
      {linkable && item.loopId && item.signal && (
        <Link className="lt-link" to={linkDevicesHref(item.loopId, params)}>Open {item.loopId} signals</Link>
      )}
    </li>
  );
};

export const ReadinessList: React.FC<{
  readiness: Pick<StructureReadiness, 'ready' | 'items' | 'kind'> | null | undefined;
  loading?: boolean;
  error?: string | null;
  /** Links to a loop's signals (the structure page); the form shows the sentences only. */
  linkable?: boolean;
  /** The form: signals typed on this loop's Signals tab count once the loop is saved. */
  draftNote?: boolean;
  /** A confirmed structure: the same check, worded as "in place" / "missing" (it was confirmed already). */
  inUse?: boolean;
}> = ({ readiness, loading, error, linkable = false, draftNote = false, inUse = false }) => {
  if (loading) return <p className="lt-note lt-ready">Checking whether it can be confirmed…</p>;
  if (error) return <p className="lt-note lt-ready">{error}</p>;
  if (!readiness || readiness.kind === 'CASCADE' || readiness.items.length === 0) return null;
  return (
    <div className="lt-ready" role="status" aria-label="Ready to confirm">
      <div className="lt-ready__head">
        {readiness.ready
          ? <LtPill>{inUse ? 'Everything in place' : 'Ready to confirm'}</LtPill>
          : <LtPill tone="warn" glyph="!">{inUse ? 'Something is missing' : 'Not ready to confirm'}</LtPill>}
        {draftNote && (
          <Toggletip variant="how-to" label="Ready to confirm">
            <p>A structure is confirmed once the signals and settings its checks need are there. Until then it waits and its loops are judged on their own.</p>
            <p>Signals added on a loop’s Signals tab count once that loop is saved.</p>
          </Toggletip>
        )}
      </div>
      <ul className="lt-ready__list">
        {readiness.items.map(i => <Item key={`${i.key}-${i.loopId ?? ''}`} item={i} linkable={linkable} />)}
      </ul>
    </div>
  );
};

export default ReadinessList;
