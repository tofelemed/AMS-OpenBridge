/**
 * CHG-335 (loop types Phase 6B round 1, plan 5.2 "Evidence Workbench: partner signals and cascade state in the window; device
 * state for the window"): what the Workbench's Signal context tab gains under the loop's own lanes.
 * - For a confirmed cascade member: the partner loop (its name opens the partner's Workbench), the cascade state shares of THIS
 *   window (the window's full row, the same cached read Investigation and Replay make; 12 h / 24 h windows only, the engine
 *   writes the pair on those), and the partner's PV / SP, OP / VP and mode over the same window - the historian lanes this tab
 *   already draws, pointed at the partner.
 * - For a loop with linked devices: their NE107 state runs inside the window.
 * A loop in no structure and with no linked device gains nothing.
 */
import React, { useMemo } from 'react';
import { Link } from 'react-router-dom';
import { useLoopMembership } from '../../../hooks/useLoopRelations';
import { evidenceHref } from '../cpaHref';
import { HistorianLanes } from '../evidence/HistorianLanes';
import { useWindowAt } from '../evidence/useWindowAt';
import { roleInLine } from '../registry/structures/structureWords';
import { CascadeShares, QueryGuard } from './PairParts';
import { WindowStateBands } from './StateBands';
import './pairEvidence.css';

/** The window kinds the engine judges a cascade pair on (the fused kinds). */
export const PAIR_KINDS = ['12h', '24h'];

interface Props {
  loopId: string;
  kind: string;
  fromMs: number;
  toMs: number;
  timeZone: string;
  timeFmt: (ms: number) => string;
}

const Inner: React.FC<Props> = ({ loopId, kind, fromMs, toMs, timeZone, timeFmt }) => {
  const { cascade, partnerId } = useLoopMembership(loopId);
  const pairKind = PAIR_KINDS.includes(kind);
  const at = useWindowAt(cascade && pairKind ? loopId : undefined, kind, new Date(toMs).toISOString());
  const shares = at.row?.cascade?.state_shares;
  const range = useMemo(() => ({ from: fromMs, to: toMs }), [fromMs, toMs]);
  const partnerRole = cascade?.partners[0]?.role;
  return (
    <>
      {cascade && partnerId && (
        <section className="pe-section" aria-label="Partner loop in this window" data-testid="partner-window">
          <div className="pe-section__head">
            <h3 className="cpm-panel-title">Partner loop</h3>
            <Link className="lt-link lt-mono" to={evidenceHref(partnerId, { kind })} title={`Open ${partnerId} in the Evidence Workbench`}>{partnerId}</Link>
            {partnerRole && <span className="pe-section__sub">{roleInLine(cascade.kind, partnerRole)}</span>}
          </div>
          <CascadeShares shares={shares} />
          <HistorianLanes loopId={partnerId} fromMs={fromMs} toMs={toMs} timeZone={timeZone} timeFmt={timeFmt} healthLane={null} />
        </section>
      )}
      <WindowStateBands loopId={loopId} range={range} label="Device states in this window"
        wrap={band => (
          <section className="pe-section" aria-label="Device states in this window">
            <h3 className="cpm-panel-title">Device states</h3>
            {band}
          </section>
        )} />
    </>
  );
};

export const WindowPairContext: React.FC<Props> = props => <QueryGuard><Inner {...props} /></QueryGuard>;

export default WindowPairContext;
