'use client';

/**
 * Explorer › Relationships. The loops this one is linked to (G13 peer topology), each opening that loop's own
 * Relationships tab, then the lineage in a disclosure that starts closed. What G13 needs is behind the ?, and the
 * empty state gives the action instead of restating the consequence the workspace banner already states.
 * CHG-203: the ? names the Loop Registry's button, Resend to analysis (the old "republish evidence" went), in one plain sentence.
 * CHG-333 (loop types Phase 6B): a loop in a confirmed cascade gains the Pair view at the top (./pair/PairView); a structure
 * still waiting for confirmation, one muted line. The Loop links and the Lineage below stay as they were.
 */
import React from 'react';
import { useNavigate } from 'react-router-dom';
import type { CpmLoop } from '../../../api/cpmApi';
import { useCpmCalculations } from '../../../hooks/useCpm';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { Toggletip } from '../../../ui/Toggletip';
import { EmptyState, KvRow, PanelHead } from '../shared';
import { explorerHref, registryHref } from '../cpaHref';
import { PairView } from './pair/PairView';

/** CHG-184 (owner review item 0): the lineage names no engine and no calculation version, so it reads no latest verdict. */
export const RelationshipsTab: React.FC<{ loop: CpmLoop; windowKind?: string }> = ({ loop, windowKind = '12h' }) => {
  const navigate = useNavigate();
  // The gate count was hardcoded as "17 gates". The catalogue endpoint reports
  // what the engine actually computes (and which gates have been observed in
  // stored results), so a pack change can no longer leave this text lying.
  const calc = useCpmCalculations();
  const gates = calc.data?.gates ?? [];
  const observed = gates.filter(g => g.observedInResults).length;
  const gatesSub = gates.length ? `${gates.length} gates (${observed} observed)` : 'gate catalogue unavailable';

  const nodes = [
    { title: 'UNS signals', sub: Object.keys(loop.tags).join(' · ') || 'none mapped' },
    {
      title: loop.loopId,
      sub: [loop.loopType, loop.criticality].filter(Boolean).join(' · ') || 'Control loop',
    },
    { title: 'CPLM pack', sub: gatesSub },
    { title: 'Evidence', sub: 'Gate results · event frames · KPI series' },
  ];

  return (
    <div>
      {/* CHG-333: nothing for a single loop */}
      <PairView loopId={loop.loopId} windowKind={windowKind} />
      <PanelHead
        title="Loop links"
        help={(
          <Toggletip variant="how-to" label="Peer topology (G13)">
            <p>Link this loop’s interacting loops in the plant model, then use Resend to analysis on its Loop Registry page.</p>
          </Toggletip>
        )}
      />
      {loop.links.length === 0 && (
        <EmptyState title="No peer links" action={{ label: 'Loop Registry →', onClick: () => navigate(registryHref(loop.loopId)) }} />
      )}
      {loop.links.map(l => (
        <KvRow key={`${l.relType}-${l.toLoopId}`} label={l.relType}>
          {/* The linked loop's own Relationships tab, so the topology can be walked loop by loop. */}
          <ObcButton variant="flat" onClick={() => navigate(explorerHref(l.toLoopId, { tab: 'Relationships' }))}>
            {l.toLoopId}
          </ObcButton>{' '}
          <span className="cpm-event-row__sub">({l.origin})</span>
        </KvRow>
      ))}

      <details className="cpm-gate-more">
        <summary>Lineage</summary>
        <div className="cpm-lineage">
          {nodes.map((n, i) => (
            <React.Fragment key={n.title}>
              <div className="cpm-lineage__node">
                <strong>{n.title}</strong>
                <span className="cpm-event-row__sub">{n.sub}</span>
              </div>
              {i < nodes.length - 1 && <span className="cpm-lineage__arrow">→</span>}
            </React.Fragment>
          ))}
        </div>
      </details>
    </div>
  );
};

export default RelationshipsTab;
