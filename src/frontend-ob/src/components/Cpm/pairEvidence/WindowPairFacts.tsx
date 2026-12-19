/**
 * CHG-335 (loop types Phase 6B round 1, plan 5.2 "Window Inspector: partner signals and cascade state in the window; device
 * state for the window"): the rows the selected-window panel gains.
 * - For a confirmed cascade member: the cascade state shares of this window (its full row, the same cached read the evidence
 *   pages make; 12 h / 24 h only, the kinds the engine judges a pair on), and the partner's signals over the window - one
 *   click to the Trend page pinned to the window (the panel has no chart of its own).
 * - For a loop with linked devices: their NE107 state runs inside the window.
 * A loop in no structure and with no linked device gains nothing.
 * CHG-379 (round 2a): the window is read from GET loops/{id}/windows/cascade (the structure valid then, the partner's result of
 * the same window, the engine's state runs). The block gains the closed-time words (the one rule, cascadeClosure), the
 * partner's finding beside its signals link, and a Cascade row of state runs over time above the device rows. A cplm-api
 * without the endpoint keeps round 1's reading (the window's full row).
 * CHG-388 (round 2b): a confirmed ratio / split range / override / feedforward member gains a Structure block with the
 * window's figures from the engine's `structure` object (the window's full row; StructureFigures, the block the Explorer
 * uses); nothing when the row carries no such object.
 * CHG-432 (loop types R02 screens): the band gains a "PV left out" row - the PV time the window's result excluded (not usable or
 * in function check), the exact device text in its tooltip - only for a loop with a device link and a result that left time out.
 */
import React, { useMemo } from 'react';
import { Link } from 'react-router-dom';
import { useLoopMembership } from '../../../hooks/useLoopRelations';
import { trendHref } from '../cpaHref';
import { KvRow } from '../shared';
import { useWindowAt } from '../evidence/useWindowAt';
import { CascadeShares, QueryGuard } from './PairParts';
import { CascadeStateChip } from '../looptypes/LoopTypeParts';
import { StructureFigures } from '../looptypes/StructureParts';
import { kindWord } from '../registry/structures/structureWords';
import { diagnosisLabel } from '../vocabulary';
import { cascadeRunRow, useCascadeWindow } from './useCascadeWindow';
import { WindowStateBands } from './StateBands';
import { PAIR_KINDS } from './WindowPairContext';
import { usePvMaskRow } from './usePvMaskRow';
import './pairEvidence.css';

interface Props { loopId: string; kind: string; windowStart: string | null; windowEnd: string | null }

const Inner: React.FC<Props> = ({ loopId, kind, windowStart, windowEnd }) => {
  const { cascade, typed, partnerId } = useLoopMembership(loopId);
  const pairKind = !!cascade && PAIR_KINDS.includes(kind) && !!windowEnd;
  // CHG-388: a Phase 5 member's window figures ride on the window's full row
  const typedAt = useWindowAt(typed && PAIR_KINDS.includes(kind) && windowEnd ? loopId : undefined, kind, windowEnd);
  const typedRow = typedAt.row;
  const cw = useCascadeWindow(loopId, kind, windowEnd, pairKind);
  // round 1's read, only when this cplm-api has no cascade window endpoint
  const at = useWindowAt(pairKind && cw.isError ? loopId : undefined, kind, windowEnd);
  const pairRecord = cw.data?.cascade ?? at.row?.cascade ?? null;
  const shares = pairRecord?.state_shares;
  const range = useMemo(() => {
    const from = windowStart ? Date.parse(windowStart) : NaN;
    const to = windowEnd ? Date.parse(windowEnd) : NaN;
    return Number.isFinite(from) && Number.isFinite(to) && to > from ? { from, to } : null;
  }, [windowStart, windowEnd]);
  const runRow = useMemo(() => cascadeRunRow(cw.data, range), [cw.data, range]);
  const maskRow = usePvMaskRow(loopId, kind, windowEnd, range);   // CHG-432
  const lead = useMemo(() => [runRow, maskRow].filter((r): r is NonNullable<typeof r> => !!r), [runRow, maskRow]);
  const partner = cw.data?.partner;
  return (
    <>
      {cascade && shares && Object.keys(shares).length > 0 && (
        <div className="pe-panel-block" data-testid="window-cascade">
          <span className="cpm-kv__label">Cascade</span>
          <CascadeStateChip closure={{ shares, closedShare: pairRecord?.closed_share, dominantState: pairRecord?.dominant_state }} />
          <CascadeShares shares={shares} />
        </div>
      )}
      {typed && typedRow?.structure && (
        <div className="pe-panel-block" data-testid="window-structure">
          <span className="cpm-kv__label">{kindWord(typed.kind)}</span>
          <StructureFigures structure={typedRow.structure} />
        </div>
      )}
      {cascade && partnerId && range && (
        <KvRow label="Partner signals">
          <Link className="lt-link lt-mono" to={trendHref(partnerId, { from: new Date(range.from).toISOString(), to: new Date(range.to).toISOString() })}
            title={`${partnerId}: PV, SP and OP over this window, on the Trend page`}>
            {partnerId} {'↗'}
          </Link>
          {partner?.diagnosis && (
            <span className="pe-section__sub" title={`${partner.loopId}: its result for the same window.`}>{` · ${diagnosisLabel(partner.diagnosis)}`}</span>
          )}
        </KvRow>
      )}
      <WindowStateBands loopId={loopId} range={range} lead={lead} label={lead.length ? 'States in this window' : 'Device states in this window'}
        wrap={band => (
          <div className="pe-panel-block">
            <span className="cpm-kv__label">{lead.length ? 'States' : 'Devices'}</span>
            {band}
          </div>
        )} />
    </>
  );
};

export const WindowPairFacts: React.FC<Props> = props => <QueryGuard><Inner {...props} /></QueryGuard>;

export default WindowPairFacts;
