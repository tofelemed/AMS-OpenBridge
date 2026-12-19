/**
 * CHG-379 (loop types Phase 6B round 2a, plan 5.2 "KPI drill-down: each new KPI lists the loops and values behind it"): the
 * pair facts of a cascade member's row in a KPI list (cplm-api row `pair`, Phase 4 CHG-342 / CHG-350) - its role, the partner
 * loop (one click to the partner's Loop Explorer), the cascade's closed time through the ONE closed-time rule (cascadeClosure,
 * the same words the loop header uses; the KPI's own "Time closed (of known time)" value stays in the Measured column) and the
 * declared normal mode with the time in it. Rows of loops in no cascade have no `pair` and show nothing.
 */
import React from 'react';
import { Link as RouterLink } from 'react-router-dom';
import type { FleetKpiPair, FleetKpiRow } from '../../../api/cpm/fleetKpis';
import { explorerHref } from '../cpaHref';
import { CascadeStateChip, RoleBadge } from '../looptypes/LoopTypeParts';
import { pct } from '../looptypes/cascadeWords';
import { normalModeWord } from '../registry/structures/structureWords';

/** Whether any row of the list carries pair facts (the column shows only then). */
export const hasPairRows = (rows: FleetKpiRow[]): boolean => rows.some(r => !!r.pair);

/** "Normal mode Cascade · 97 %" when the loop has a declared normal mode; null otherwise. */
export function normalModeText(p: FleetKpiPair | null | undefined): string | null {
  if (!p?.normalMode) return null;
  const share = typeof p.normalModePct === 'number' ? ` · ${pct(p.normalModePct)}` : '';
  return `Normal mode ${normalModeWord(p.normalMode)}${share}`;
}

/** `closure` false on the Cascade open list, whose Measured column is that same closed time (each fact once). */
export const KpiPairCell: React.FC<{ pair: FleetKpiPair | null | undefined; closure?: boolean }> = ({ pair, closure = true }) => {
  if (!pair) return <>—</>;
  const mode = normalModeText(pair);
  return (
    <span className="lt6-structure" data-testid="kpi-pair">
      {pair.role && <RoleBadge kind="CASCADE" role={pair.role} />}
      {pair.partnerLoopId && (
        <span className="lt6-partner">
          with{' '}
          <RouterLink className="lt-link lt-mono" to={explorerHref(pair.partnerLoopId)} title={`Open ${pair.partnerLoopId} in the Loop Explorer`}>
            {pair.partnerLoopId}
          </RouterLink>
        </span>
      )}
      {closure && <CascadeStateChip closure={{
        closedShare: pair.closedShare, unknownShare: pair.unknownShare, closedOfKnown: pair.closedOfKnown, dominantState: pair.dominantState,
      }} />}
      {mode && <span className="lt6-partner" title="The mode this loop normally runs in, and its time in that mode in this window.">{mode}</span>}
    </span>
  );
};

export default KpiPairCell;
