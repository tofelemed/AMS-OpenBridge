/**
 * CHG-332 (loop types Phase 6B round 1, plan 5.2 "Loop header"): what the band at the top of every loop page gains for a loop
 * in a structure - its type and role, the partner loop (one click opens the same page for it), and the cascade state now.
 * Nothing shows for a single loop. Reads: the ONE shared structure list; for a confirmed cascade also the loop's newest 12 h
 * result (gates/latest, the same cached read Summary and Calculations use), whose `cascade` the engine wrote. "Now" is the
 * newest result: the engine judges a cascade per window, every 15 minutes; the tooltip names the window.
 * CHG-376 (round 2a): the state reads through the one closed-time rule (cascadeClosure): "Cascade closed" only at >= 95 % of the
 * known time, else "Mostly closed (83 %)" - the KPI's number - so the header no longer says closed while the cause says not.
 * CHG-384 (round 2b): a confirmed ratio / split range / override / feedforward member also reads the newest 12 h result, and
 * its `structure` object gives one state chip beside the badge ("Selected 82 %", "Valve B: stuck"); none when absent.
 */
import React, { useContext } from 'react';
import { QueryClientContext, useQuery } from '@tanstack/react-query';
import { ApiError } from '../../../api/apiFetch';
import { getLatestGates } from '../../../api/cpm/gates';
import { useLoopMembership } from '../../../hooks/useLoopRelations';
import { fmtInstantBare } from '../context/LoopContextBar';
import { CascadeStateChip, PartnerLink, RoleBadge } from './LoopTypeParts';
import { StructureStateChip } from './StructureParts';

/** The newest 12 h result: the same key, read and retry rule as useCpm's useLatestGates, so the pages share one cached read. */
function useNewestResult(loopId: string, enabled: boolean) {
  return useQuery({
    queryKey: ['cpm', 'gates', loopId, '12h'],
    queryFn: ({ signal }) => getLatestGates(loopId, '12h', signal),
    enabled,
    retry: (count, err) => !(err instanceof ApiError && err.status === 404) && count < 2,
  });
}

const Header: React.FC<{ loopId: string; onLoop: (loopId: string) => void }> = ({ loopId, onLoop }) => {
  const { memberships, cascade, typed } = useLoopMembership(loopId);
  const latest = useNewestResult(loopId, !!cascade || !!typed);
  if (!memberships.length) return null;
  const c = latest.data?.cascade;
  const when = latest.data?.windowEnd ? `window ending ${fmtInstantBare(latest.data.windowEnd)}` : null;
  return (
    <span className="lt6-structure" data-testid="loop-structure">
      {memberships.map(m => (
        <React.Fragment key={m.structure.structureId}>
          <RoleBadge kind={m.kind} role={m.role} waiting={m.waiting} />
          {m.partners.map((p, i) => (
            <PartnerLink key={p.loopId} loopId={loopId} partnerId={p.loopId} onOpen={onLoop}
              prefix={i === 0 ? 'with' : ''} suffix={i < m.partners.length - 1 ? ',' : undefined} />
          ))}
        </React.Fragment>
      ))}
      {cascade && c && (
        <CascadeStateChip closure={{ shares: c.state_shares, closedShare: c.closed_share, dominantState: c.dominant_state }}
          when={when} />
      )}
      {typed && <StructureStateChip structure={latest.data?.structure} when={when} />}
    </span>
  );
};

/** Renders nothing where no query client is provided (a page shown on its own, as in some tests). */
export const LoopStructureHeader: React.FC<{ loopId: string; onLoop: (loopId: string) => void }> = props =>
  useContext(QueryClientContext) ? <Header {...props} /> : null;

export default LoopStructureHeader;
