/**
 * CHG-378 (loop types Phase 6B round 2a, plan 5.2 "Loop Events"): what a cascade pair episode gains on the page.
 * - EpisodePairRow: one short line in the list row - "Cause LT_FIC10102 · affects LT_TIC10101", the same words under both
 *   loops (the row heads with the loop it is counted on, so "Affected by <that loop>" read wrong on the lab); the cause in words
 *   in the tooltip. Plain text: the row is a button.
 * - EpisodePairFacts: the panel's "Cause" and "Affected" rows. Each loop is a link that shows that loop's episodes on this
 *   page (the other filters and the episode kept), as the pair episode is listed under both loops.
 * Nothing shows for an episode that is not a pair problem.
 * CHG-434 (loop types R02): an open episode whose finding moved to the cascade partner (`linkedLoopId`) says "Linked to <loop>"
 * in the row line and as a "Linked" row with the loop link in the panel; every other episode is as before.
 */
import React from 'react';
import { Link, useLocation } from 'react-router-dom';
import type { CpmEventFrame } from '../../../api/cpmApi';
import type { EventLinked } from '../../../api/cpm/looptypes';
import { LINKED_HELP, linkedLoopText } from '../looptypes/r02Words';
import { KvRow } from '../shared';
import { episodePair, loopFilterHref, pairRowLine } from './eventPair';
import '../registry/looptypes/looptypes.css';

type PairEvent = Pick<CpmEventFrame, 'loop_id' | 'pair'> & EventLinked;
/** CHG-434: the partner an open episode's finding moved to, or null. */
const linkedOf = (e: PairEvent): string | null => (typeof e.linkedLoopId === 'string' && e.linkedLoopId.trim() ? e.linkedLoopId.trim() : null);

export const EpisodePairRow: React.FC<{ event: PairEvent }> = ({ event }) => {
  const v = episodePair(event);
  const linked = linkedOf(event);
  if (!v && !linked) return null;
  const text = [v ? pairRowLine(v) : null, linked ? linkedLoopText(linked) : null].filter(Boolean).join(' · ');
  const title = [v ? `${v.cause}. ${v.help}` : null, linked ? LINKED_HELP : null].filter(Boolean).join(' ');
  return (
    <span className="cpm-event-row__sub cpm-episodes__line" title={title} data-testid="episode-pair">
      {text}
    </span>
  );
};

const LoopLink: React.FC<{ loopId: string }> = ({ loopId }) => {
  const loc = useLocation();
  return (
    <Link className="lt-link lt-mono" to={loopFilterHref(loc.pathname, loc.search, loopId)} title={`Show the episodes of ${loopId}`}>
      {loopId}
    </Link>
  );
};

export const EpisodePairFacts: React.FC<{ event: PairEvent }> = ({ event }) => {
  const v = episodePair(event);
  const linked = linkedOf(event);
  if (!v && !linked) return null;
  return (
    <>
      {v && (
        <KvRow label="Cause">
          <span title={v.help}>{v.cause}</span>
          {v.causeLoop && <> · <LoopLink loopId={v.causeLoop} /></>}
        </KvRow>
      )}
      {v && v.affected.length > 0 && (
        <KvRow label="Affected">
          {v.affected.map((id, i) => <React.Fragment key={id}>{i > 0 && ', '}<LoopLink loopId={id} /></React.Fragment>)}
        </KvRow>
      )}
      {linked && (
        <KvRow label="Linked">
          <span title={LINKED_HELP} data-testid="episode-linked"><LoopLink loopId={linked} /></span>
        </KvRow>
      )}
    </>
  );
};
