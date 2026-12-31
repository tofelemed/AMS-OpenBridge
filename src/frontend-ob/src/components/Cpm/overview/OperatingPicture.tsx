/**
 * CHG-082 / CHG-085: the Overview's operating picture, from cplm-api `GET /fleet/kpis` (rules, formulas and evidence:
 * kpi_calculation_logic/KPI-LOGIC.md).
 *
 * - Ten KPI cards, five to a row (CHG-119, CHG-127): label, coloured icon and the count; each card opens the drill-down
 *   listing exactly those loops with the value behind each one. Its share of a NAMED denominator and the rule appear on hover.
 * - CHG-089: counted on the page's fused window (12h default, 24h on request); every link carries it.
 * - CHG-155 (owner review): the monitored count is a small note above the cards, with no ?; no change since 24 h ago and no
 *   loop state breakdown bar.
 * - CHG-177 (owner review, Overview v2): no card around the note and the cards; they sit on the page's five-column grid, the
 *   same columns as the panels below (five to a row down to 960 px, two below). A failure or "No monitored loops" keeps
 *   its panel.
 * - CHG-376 (loop types Phase 6B round 2a): after the ten cards, "Cascade open" (only when the scope has a measured cascade) and
 *   "Device health" (only when a loop in scope has a linked device), each opening its list; the monitored line gains
 *   "N counted on the partner loop" when the engine counted a pair's problem on the other loop (PairHealthCards).
 * - CHG-455: when the results stop, the cards keep the last complete picture (its time appears left of How to read); older
 *   than one window length they lose their colour. A figure no loop was judged for is "—", never 0. Not assessable, Stale and
 *   Never evaluated are always as of now.
 * - CHG-456: Oscillating, Suspected valve problem and Excessive actuator effort name the loops with a weaker sign beside the
 *   number ("+16 detected"), a link to their own list; the number, its tone and the card's own link stay as they are.
 */
import React from 'react';
import type { CpmFleetScope } from '../../../api/cpmApi';
import type { FleetKpiFigure, FleetKpiScope } from '../../../api/cpm/fleetKpis';
import { EmptyState, QueryError } from '../shared';
import { kpiHref, registryHref } from '../cpaHref';
import { useFleetKpis } from '../kpi/useFleetKpis';
import { KpiCard } from '../kpi/KpiCard';
import { KPI_META, kpiIconTone } from '../kpi/kpiMeta';
import { KPI_GROUPS, assessedOf, detectedOf, figureText, hasBase, isAsOfNow, kpiTone, pct, reasonsText, shareText } from '../kpi/fleetKpiView';
import { useResultTime } from '../useResultTime';
import { CountedOnPartnerNote, DeviceHealthCard } from './PairHealthCards';

const Card: React.FC<{
  f: FleetKpiFigure; scope?: FleetKpiScope; sub?: React.ReactNode;
  /** The assessed loops of the picture, and whether that picture is older than its own window. */
  assessed: number; past: boolean;
}> = ({ f, scope, sub, assessed, past }) => {
  const meta = KPI_META[f.key];
  if (!meta) return null;
  const known = hasBase(f, assessed);
  const neutral = !known || (past && !isAsOfNow(f.key));
  const detected = known && f.detected ? detectedOf(f.key) : undefined;
  return (
    <KpiCard headed Icon={meta.Icon} value={figureText(f, assessed)} label={f.label}
      tone={neutral ? 'muted' : kpiTone(f)} iconTone={neutral ? 'none' : kpiIconTone(f)}
      title={`${f.rule}.`} to={kpiHref(f.key, scope)} sub={sub ?? shareText(f, assessed)}
      also={detected && { text: `+${f.detected} detected`, to: kpiHref(detected.key, scope), past }} />
  );
};

/** The device-health card in its list item; an item with no card is hidden (CSS :empty), so it leaves no empty cell. */
const DeviceHealthItem: React.FC<{ scope: FleetKpiScope; newestResultAt?: string | null }> = props => (
  <div role="listitem" className="cpm-ov-cards__optional"><DeviceHealthCard {...props} /></div>
);

export const OperatingPicture: React.FC<{ scope?: CpmFleetScope; windowKind?: string }> = ({ scope: plant, windowKind }) => {
  const scope: FleetKpiScope = { ...plant, windowKind };
  const q = useFleetKpis(scope);
  const k = q.data;
  const { past } = useResultTime(k, windowKind ?? '12h');
  const judged = { assessed: k ? assessedOf(k) : 0, past };
  const figures = new Map((k?.kpis ?? []).map(f => [f.key, f]));
  const pick = (keys: readonly string[]) => keys.map(key => figures.get(key as FleetKpiFigure['key'])).filter((f): f is FleetKpiFigure => !!f);
  const performance = pick([...KPI_GROUPS[0].keys, ...KPI_GROUPS[1].keys]);
  const coverage = pick(KPI_GROUPS[2].keys);
  const cascade = pick(['cascade-open']);   // CHG-376: sent only when the scope has a measured cascade

  return (
    <section className="cpm-op" aria-label="Operating picture">
      {(k || !q.isError) && <p className="cpm-op__count">
        {k ? `${k.monitored} ${k.monitored === 1 ? 'loop' : 'loops'} monitored` : 'Loading…'}
        {k && <CountedOnPartnerNote figure={figures.get('counted-on-partner')} scope={scope} />}
      </p>}
      {q.isError && !k && <div className="cpm-surface"><QueryError title="Operating picture unavailable" error={q.error} retry={() => void q.refetch()} /></div>}
      {/* CHG-098 (SME review 2 #29): widen the scope or enable monitoring. */}
      {k && k.monitored === 0 && <div className="cpm-surface"><EmptyState title="No monitored loops"
        copy="No loop in this plant scope has monitoring enabled. Widen the plant scope above, or onboard and enable loops in the Loop Registry."
        next={[{ label: 'Loop Registry', to: registryHref() }]} /></div>}
      {k && k.monitored > 0 && (
        <div className="cpm-kpicards cpm-kpicards--5 cpm-ov-cards" role="list" aria-label="Loop KPIs">
          {performance.map(f => <div role="listitem" key={f.key}><Card f={f} scope={scope} {...judged} /></div>)}
          {coverage.map(f => (
            <div role="listitem" key={f.key}>
              <Card f={f} scope={scope} {...judged}
                sub={f.key === 'not-assessable' && f.count > 0 ? reasonsText(k) : `${pct(f.count, f.denominator)} % of monitored`} />
            </div>
          ))}
          {cascade.map(f => <div role="listitem" key={f.key}><Card f={f} scope={scope} {...judged} /></div>)}
          <DeviceHealthItem scope={scope} newestResultAt={k.newestResultAt} />
        </div>
      )}
    </section>
  );
};

export default OperatingPicture;
