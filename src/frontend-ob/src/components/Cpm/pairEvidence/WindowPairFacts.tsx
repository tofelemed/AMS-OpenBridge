/**
 * CHG-335 (loop types Phase 6B round 1, plan 5.2 "Window Inspector: partner signals and cascade state in the window; device
 * state for the window"): the rows the selected-window panel gains.
 * - For a confirmed cascade member: the cascade state shares of this window (its full row, the same cached read the evidence
 *   pages make; 12 h / 24 h only, the kinds the engine judges a pair on), and the partner's signals over the window - one
 *   click to the Trend page pinned to the window (the panel has no chart of its own).
 * - For a loop with linked devices: their NE107 state runs inside the window.
 * A loop in no structure and with no linked device gains nothing.
 */
import React, { useMemo } from 'react';
import { Link } from 'react-router-dom';
import { useLoopMembership } from '../../../hooks/useLoopRelations';
import { trendHref } from '../cpaHref';
import { KvRow } from '../shared';
import { useWindowAt } from '../evidence/useWindowAt';
import { CascadeShares, QueryGuard } from './PairParts';
import { WindowStateBands } from './StateBands';
import { PAIR_KINDS } from './WindowPairContext';
import './pairEvidence.css';

interface Props { loopId: string; kind: string; windowStart: string | null; windowEnd: string | null }

const Inner: React.FC<Props> = ({ loopId, kind, windowStart, windowEnd }) => {
  const { cascade, partnerId } = useLoopMembership(loopId);
  const at = useWindowAt(cascade && PAIR_KINDS.includes(kind) && windowEnd ? loopId : undefined, kind, windowEnd);
  const shares = at.row?.cascade?.state_shares;
  const range = useMemo(() => {
    const from = windowStart ? Date.parse(windowStart) : NaN;
    const to = windowEnd ? Date.parse(windowEnd) : NaN;
    return Number.isFinite(from) && Number.isFinite(to) && to > from ? { from, to } : null;
  }, [windowStart, windowEnd]);
  return (
    <>
      {cascade && shares && Object.keys(shares).length > 0 && (
        <div className="pe-panel-block" data-testid="window-cascade">
          <span className="cpm-kv__label">Cascade</span>
          <CascadeShares shares={shares} />
        </div>
      )}
      {cascade && partnerId && range && (
        <KvRow label="Partner signals">
          <Link className="lt-link lt-mono" to={trendHref(partnerId, { from: new Date(range.from).toISOString(), to: new Date(range.to).toISOString() })}
            title={`${partnerId}: PV, SP and OP over this window, on the Trend page`}>
            {partnerId} {'↗'}
          </Link>
        </KvRow>
      )}
      <WindowStateBands loopId={loopId} range={range} label="Device states in this window"
        wrap={band => (
          <div className="pe-panel-block">
            <span className="cpm-kv__label">Devices</span>
            {band}
          </div>
        )} />
    </>
  );
};

export const WindowPairFacts: React.FC<Props> = props => <QueryGuard><Inner {...props} /></QueryGuard>;

export default WindowPairFacts;
