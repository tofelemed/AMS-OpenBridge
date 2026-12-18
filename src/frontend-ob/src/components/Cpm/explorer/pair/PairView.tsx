'use client';

/**
 * CHG-333 (loop types Phase 6B round 1, plan 5.2 "Loop Explorer: Relationships, pair view"): the top of the Relationships
 * tab for a loop in a CONFIRMED cascade - both loops side by side (each with its role and its normal mode; the partner opens
 * its own Relationships tab, as the peer links below do), who leads (from the newest result), and the cascade state over
 * the last 24 hours as a band. A structure still waiting for confirmation is one muted line. A single loop shows nothing.
 * Reads: the ONE shared structure list, each member's normal mode, the cached newest result (gates/latest, the same read
 * as the tab counts) and one window-summary read for the band. Each part that has no data is simply not drawn.
 */
import React from 'react';
import { useNavigate } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { useLatestGates } from '../../../../hooks/useCpm';
import { useLoopMembership, type LoopMembership } from '../../../../hooks/useLoopRelations';
import { useNormalMode } from '../../../../hooks/useLoopTypes';
import { Toggletip } from '../../../../ui/Toggletip';
import { KvRow, PanelHead } from '../../shared';
import { explorerHref } from '../../cpaHref';
import { fmtInstantBare } from '../../context/LoopContextBar';
import { StateBand } from '../../looptypes/StateBand';
import { normalModeWord, roleWord } from '../../registry/structures/structureWords';
import { pairMembers, waitingLines, whoLeadsLine, type PairMember } from './pairLogic';
import { usePairWindows } from './usePairWindows';
import '../../registry/looptypes/looptypes.css';
import './pair.css';

const MemberCard: React.FC<{ m: PairMember; kind: string; windowKind: string }> = ({ m, kind, windowKind }) => {
  const navigate = useNavigate();
  const mode = useNormalMode(m.loopId);
  const modeText = mode.data ? normalModeWord(mode.data.normalMode) : mode.isLoading ? '…' : '—';
  return (
    <div className={`lt6x-pair__card${m.self ? ' lt6x-pair__card--self' : ''}`} data-testid="pair-member">
      <div className="lt6x-pair__name">
        {m.self ? (
          <>
            <strong className="lt-mono">{m.loopId}</strong>
            <span className="lt-muted">This loop</span>
          </>
        ) : (
          <ObcButton variant="flat" onClick={() => navigate(explorerHref(m.loopId, { tab: 'Relationships', kind: windowKind }))}>
            {m.loopId}
          </ObcButton>
        )}
      </div>
      <KvRow label="Role">{roleWord(kind, m.role)}</KvRow>
      <KvRow label="Normal mode">{modeText}</KvRow>
    </div>
  );
};

const Pair: React.FC<{ loopId: string; cascade: LoopMembership; windowKind: string }> = ({ loopId, cascade, windowKind }) => {
  const latest = useLatestGates(loopId, windowKind);
  const band = usePairWindows(loopId, windowKind, true);
  const when = latest.data?.windowEnd ? `window ending ${fmtInstantBare(latest.data.windowEnd)}` : null;
  const leads = whoLeadsLine(latest.data?.cascade, when);
  return (
    <section className="lt6x-pair" aria-label="Pair">
      <PanelHead
        title="Pair"
        help={(
          <Toggletip variant="how-to" label="Pair">
            <p>The two loops of this cascade. The band shows how the cascade ran over the last 24 hours.</p>
          </Toggletip>
        )}
      />
      <div className="lt6x-pair__cards">
        {pairMembers(cascade, loopId).map(m => <MemberCard key={m.loopId} m={m} kind={cascade.kind} windowKind={windowKind} />)}
      </div>
      {leads && (
        <KvRow label="Who leads"><span title={leads.title}>{leads.text}</span></KvRow>
      )}
      {band.segments.length > 0 && (
        <div className="lt6x-pair__band">
          <StateBand label="Cascade state over the last 24 hours" from={band.from} to={band.to}
            rows={[{ key: 'cascade', name: 'Last 24 h', segments: band.segments }]} />
        </div>
      )}
    </section>
  );
};

/** The Pair view for a confirmed cascade; one muted line per structure still waiting; nothing for a single loop. */
export const PairView: React.FC<{ loopId: string; windowKind: string }> = ({ loopId, windowKind }) => {
  const { memberships, cascade } = useLoopMembership(loopId);
  const waiting = waitingLines(memberships);
  if (!cascade && waiting.length === 0) return null;
  return (
    <div className="lt6x-pair-wrap" data-testid="pair-view">
      {cascade && <Pair loopId={loopId} cascade={cascade} windowKind={windowKind} />}
      {waiting.map(w => <p key={w.key} className="lt-note lt6x-pair__waiting">{w.text}</p>)}
    </div>
  );
};

export default PairView;
