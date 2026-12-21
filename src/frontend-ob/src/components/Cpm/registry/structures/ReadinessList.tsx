/**
 * CHG-381 / CHG-382 (loop types Phase 6B round 2b, cplm-api CHG-358 readiness): "is it ready to confirm?" in plain words. The
 * head says "Ready to confirm" or "! Not ready"; each item is a line: a met one says where its value comes from (a loop's
 * signal "LT_FIC10403 · Wild flow", a member loop, or the structure setting), a missing one its sentence from the server and,
 * when it names a loop's signal, a link that opens that loop's Edit loop on Signals; an optional one (feedforward on / off)
 * is a muted line that never blocks. A cascade is always ready and has no items: nothing shows for it.
 * CHG-452 (UI cleanup Phase 4): only what is missing and what comes from a loop's signal is listed (a member loop is in the Loops
 * card, a structure setting in Settings or the form's field); no ?. The missing signal's link opens that loop's Edit loop on
 * Signals (a signal path is typed there; the device link of an existing signal is the loop page's own).
 */
import React from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import type { ReadinessItem, StructureReadiness } from '../../../../api/cpm/structures';
import { memberSignalWord } from '../../looptypes/structureTypeWords';
import { LtPill } from '../looptypes/LtParts';
import { loopPageHref } from '../registryUrl';
import { notReadyText } from './structureWords';

/** Where a met item's value comes from. The controller's own valve position reads "Valve position". */
export function sourceWord(i: Pick<ReadinessItem, 'loopId' | 'signal'>): string {
  if (i.loopId && i.signal) return `${i.loopId} · ${i.signal.toUpperCase() === 'VP' ? 'Valve position' : memberSignalWord(i.signal.toUpperCase())}`;
  if (i.loopId) return `Loop ${i.loopId}`;
  return 'Structure setting';
}

/** The loop's page with Edit loop open on Signals, the list's address kept. */
const signalsHref = (loopId: string, params: URLSearchParams): string => {
  const q = new URLSearchParams(params);
  q.set('edit', 'signals');
  return loopPageHref(loopId, q);
};

/** CHG-452: a met item is listed only when it comes from a loop's signal. */
const listed = (i: ReadinessItem): boolean => i.state !== 'MET' || (!!i.loopId && !!i.signal);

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
        <Link className="lt-link" to={signalsHref(item.loopId, params)}>Open {item.loopId} signals</Link>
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
  /** Kept for the callers; no longer shows anything (CHG-452: no ?). */
  draftNote?: boolean;
  /** A confirmed structure: the same check, worded as "in place" / "missing" (it was confirmed already). */
  inUse?: boolean;
}> = ({ readiness, loading, error, linkable = false, inUse = false }) => {
  if (loading) return <p className="lt-note lt-ready">Checking…</p>;
  if (error) return <p className="lt-note lt-ready">{error}</p>;
  if (!readiness || readiness.kind === 'CASCADE' || readiness.items.length === 0) return null;
  const items = readiness.items.filter(listed);
  return (
    <div className="lt-ready" role="status" aria-label="Ready to confirm">
      <div className="lt-ready__head">
        {readiness.ready
          ? <LtPill>{inUse ? 'Everything in place' : 'Ready to confirm'}</LtPill>
          : <LtPill tone="warn" glyph="!">{inUse ? 'Something is missing' : 'Not ready to confirm'}</LtPill>}
      </div>
      {items.length > 0 && (
        <ul className="lt-ready__list">
          {items.map(i => <Item key={`${i.key}-${i.loopId ?? ''}`} item={i} linkable={linkable} />)}
        </ul>
      )}
    </div>
  );
};

export default ReadinessList;
