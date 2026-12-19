/**
 * CHG-378 (loop types Phase 6B round 2a, plan 5.2 "Loop Events"): what a cascade pair episode gains on the page.
 * - EpisodePairRow: one short line in the list row - "Cause LT_FIC10102 · affects LT_TIC10101", the same words under both
 *   loops (the row heads with the loop it is counted on, so "Affected by <that loop>" read wrong on the lab); the cause in words
 *   in the tooltip. Plain text: the row is a button.
 * - EpisodePairFacts: the panel's "Cause" and "Affected" rows. Each loop is a link that shows that loop's episodes on this
 *   page (the other filters and the episode kept), as the pair episode is listed under both loops.
 * Nothing shows for an episode that is not a pair problem.
 */
import React from 'react';
import { Link, useLocation } from 'react-router-dom';
import type { CpmEventFrame } from '../../../api/cpmApi';
import { KvRow } from '../shared';
import { episodePair, loopFilterHref, pairRowLine } from './eventPair';
import '../registry/looptypes/looptypes.css';

export const EpisodePairRow: React.FC<{ event: Pick<CpmEventFrame, 'loop_id' | 'pair'> }> = ({ event }) => {
  const v = episodePair(event);
  if (!v) return null;
  const text = pairRowLine(v);
  return (
    <span className="cpm-event-row__sub cpm-episodes__line" title={`${v.cause}. ${v.help}`} data-testid="episode-pair">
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

export const EpisodePairFacts: React.FC<{ event: Pick<CpmEventFrame, 'loop_id' | 'pair'> }> = ({ event }) => {
  const v = episodePair(event);
  if (!v) return null;
  return (
    <>
      <KvRow label="Cause">
        <span title={v.help}>{v.cause}</span>
        {v.causeLoop && <> · <LoopLink loopId={v.causeLoop} /></>}
      </KvRow>
      {v.affected.length > 0 && (
        <KvRow label="Affected">
          {v.affected.map((id, i) => <React.Fragment key={id}>{i > 0 && ', '}<LoopLink loopId={id} /></React.Fragment>)}
        </KvRow>
      )}
    </>
  );
};
