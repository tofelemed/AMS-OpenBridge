/**
 * This loop's KPIs on the Loop Explorer summary — the same compact cards as the Overview, for one loop and its newest window of the
 * chosen kind: value, the change since the window 24 h earlier, and for coverage its bar. A card opens a dialog with its meaning, the
 * gate that judges it (Inspect Gn →) and where the number is proven, so every KPI keeps its drill-down. "Not measured in this
 * window" is said once, for the whole row of cards, not on each card.
 *
 * CHG-185 (owner review item 4, decision Q2): the Overview's card layout — title at top, then the value — and one grid of all nine
 * cards that wraps by width, in the groups' order; the group is a small line on each card. The explanation is a ? tip beside the title.
 * CHG-433 (loop types R02 screens): `matrix` (the page's served gate row) adds the normal-mode detail and the time-weighted note
 * to the card tooltips (same window only) and names a cascade master's OP travel "Slave demand movement".
 */
import { pipelineStep, usePipelineAccess } from '../../access';
import React, { useState } from 'react';
import { useSearchParams } from 'react-router-dom';
import type { CpmLoop } from '../../../../api/cpmApi';
import type { CpmGateMatrix } from '../../../../api/cpm/gates';
import { sameInstant } from '../../evidence/useWindowAt';
import { isSlaveDemand, normalModeDetailTip, statBasisNote } from '../../looptypes/r02Words';
import { normalModeDetailRawOf, observedTimeOf, opTravelMeaningOf, statBasisOf } from '../../looptypes/r02Read';
import { EmptyState, PanelHead, QueryError } from '../../shared';
import { calculationsHref, historicalHref, pipelineHref, windowsHref } from '../../cpaHref';
import { KpiCard } from '../../kpi/KpiCard';
import type { KpiIconTone } from '../../kpi/kpiMeta';
import { LOOP_KPI_GROUPS, loopKpiCards, type LoopKpiCardModel, type LoopKpiR02 } from '../../kpi/loopKpiView';
import LoopKpiDialog from './LoopKpiDialog';
import { useLoopKpis } from './useLoopKpis';

/** CHG-097 (SME review 2 #26): the signals each trend-proven KPI is read from (Historical shows these, the window shaded). */
const SIGNALS_OF: Record<string, string> = {
  service: 'pv,sp,op', variability: 'pv,sp', saturation: 'op,vp', sp: 'sp,pv',
};

const GROUP_TITLE = new Map(LOOP_KPI_GROUPS.map(g => [g.id, g.title]));
const GROUP_RANK = new Map(LOOP_KPI_GROUPS.map((g, i) => [g.id, i]));

/** The Overview's icon colours (kpiMeta): blue for mode, amber for a value that needs a look, slate otherwise; no green. */
const iconToneOf = (c: LoopKpiCardModel): KpiIconTone => (c.tone === 'warn' ? 'warn' : c.key === 'service' ? 'mode' : 'none');

/** CHG-433: what the served gate row adds; the window-bound notes only when the row is the cards' own window. */
export function loopKpiR02(matrix: CpmGateMatrix | null | undefined, windowEnd: string | null): LoopKpiR02 {
  if (!matrix) return {};
  const same = !!windowEnd && sameInstant(matrix.windowEnd, windowEnd);
  const statNote = same ? statBasisNote(statBasisOf(matrix), observedTimeOf(matrix)) : null;
  return {
    // the time-weighted note once per card: the stat note carries it with the observed time
    normalModeTip: same ? normalModeDetailTip(normalModeDetailRawOf(matrix), { basisNote: !statNote }) : null,
    statNote,
    slaveDemand: isSlaveDemand(opTravelMeaningOf(matrix), matrix.cascade?.role),
  };
}

export const LoopKpiCards: React.FC<{ loop: CpmLoop; windowKind?: string; gateKeys?: string[]; matrix?: CpmGateMatrix | null }> = ({ loop, windowKind = '12h', gateKeys, matrix }) => {
  const canPipeline = usePipelineAccess();
  const q = useLoopKpis(loop.loopId, windowKind);
  const [, setParams] = useSearchParams();
  const [openKey, setOpenKey] = useState<string | null>(null);
  const k = q.data;
  const end = k?.current?.windowEnd ?? null;
  // CHG-092 (SME 2 #9): the trend covers THIS window (12 h or 24 h); Calculations opens the card's metric
  const hours = windowKind === '24h' ? 24 : 12;
  const from = end ? new Date(Date.parse(end) - hours * 3600_000).toISOString() : null;
  const proofOf = (c: LoopKpiCardModel) =>
    c.proof === 'calculations' ? { label: 'Calculation proof ↗', href: calculationsHref(loop.loopId, { kind: windowKind, metric: c.metric }) }
      : c.proof === 'windows' ? { label: 'Window Inspector ↗', href: windowsHref(loop.loopId, { profile: windowKind, window: end }) }
        : { label: 'Historical ↗', href: historicalHref(loop.loopId, { from, to: end, kind: windowKind, window: end, signals: SIGNALS_OF[c.key] ?? null, focus: c.label }) };
  // stable sort: the cards of a group stay together and in their own order, as the three group rows showed them
  const cards = (k?.current ? loopKpiCards(k, loopKpiR02(matrix, end)) : []).sort((a, b) => (GROUP_RANK.get(a.group) ?? 0) - (GROUP_RANK.get(b.group) ?? 0));
  const selected = cards.find(c => c.key === openKey);
  const inspect = (gate: string) => {
    setOpenKey(null);
    setParams(p => { p.set('gate', gate); return p; }, { replace: true });
  };

  return (
    <section className="cpm-summary-section" aria-label="Loop KPIs">
      <PanelHead title="Loop KPIs"
        right={cards.some(c => c.value === '—') ? <span className="cpm-op__muted">— not measured in this window</span> : undefined} />
      {q.isError && <QueryError title="Loop KPIs unavailable" error={q.error} retry={() => void q.refetch()} />}
      {/* CHG-098 (SME review 2 #29): what to try while there is no window. */}
      {k && !k.current && <EmptyState title="No evaluated window yet"
        copy="The KPIs appear once this loop completes an evaluation window. Switch 12 h / 24 h at the top of the page, or check Pipeline Health if a result is overdue."
        next={pipelineStep(canPipeline, pipelineHref())} />}
      {/* CHG-092 (SME review 2 #22): grouped by what they tell the engineer; the cards that bear on the finding are outlined.
          CHG-185 (Q2): one grid; each card names its group. */}
      {cards.length > 0 && (
        <div className="cpm-kpicards cpm-kpicards--loop" role="list">
          {cards.map(c => (
            <div role="listitem" key={c.key}>
              <KpiCard headed Icon={c.Icon} value={c.value} label={c.label} sub={c.sub} tone={c.tone} iconTone={iconToneOf(c)}
                relevant={c.relevant} bar={c.bar} title={c.title} group={GROUP_TITLE.get(c.group)} onOpen={() => setOpenKey(c.key)} />
            </div>
          ))}
        </div>
      )}
      {selected && <LoopKpiDialog card={selected} proof={proofOf(selected)} gateKeys={gateKeys} onInspect={inspect} onClose={() => setOpenKey(null)} />}
    </section>
  );
};

export default LoopKpiCards;
