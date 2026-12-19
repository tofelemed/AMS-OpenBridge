/**
 * CHG-387 (loop types Phase 6B round 2b): the sibling of KpiPairCell for a ratio, split range, override or feedforward member
 * on a KPI drill-down row - its kind and role, the other loops (one click to each one's Loop Explorer) and, when the row
 * carries the engine's `structure` object (a cplm-api that passes it, as it does `pair`), its state in one word. The
 * membership comes from the ONE shared structure list (the page passes it in), so the cell works without a backend change.
 */
import React from 'react';
import { Link as RouterLink } from 'react-router-dom';
import type { CpmStructureResult } from '../../../api/cpm/looptypes';
import type { FleetKpiRow } from '../../../api/cpm/fleetKpis';
import type { LoopMembership } from '../../../hooks/useLoopRelations';
import { explorerHref } from '../cpaHref';
import { RoleBadge } from '../looptypes/LoopTypeParts';
import { StructureStateChip } from '../looptypes/StructureParts';

export type TypedOf = (loopId: string) => LoopMembership | null;

/** Whether any row is a Phase 5 member (the Structure column shows only then). */
export const hasTypedRows = (rows: FleetKpiRow[], typedOf?: TypedOf): boolean =>
  rows.some(r => !!r.structure || !!typedOf?.(r.loopId));

export const KpiStructureCell: React.FC<{ membership: LoopMembership | null | undefined; structure?: CpmStructureResult | null }> = ({
  membership, structure,
}) => {
  if (!membership && !structure) return <>—</>;
  return (
    <span className="lt6-structure" data-testid="kpi-structure">
      {membership && <RoleBadge kind={membership.kind} role={membership.role} />}
      {membership && membership.partners.length > 0 && (
        <span className="lt6-partner">
          with{' '}
          {membership.partners.map((p, i) => (
            <React.Fragment key={p.loopId}>
              {i > 0 && ', '}
              <RouterLink className="lt-link lt-mono" to={explorerHref(p.loopId)} title={`Open ${p.loopId} in the Loop Explorer`}>{p.loopId}</RouterLink>
            </React.Fragment>
          ))}
        </span>
      )}
      <StructureStateChip structure={structure} />
    </span>
  );
};

export default KpiStructureCell;
