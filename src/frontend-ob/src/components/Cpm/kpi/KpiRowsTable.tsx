/**
 * CHG-082 / CHG-085: the loops behind one KPI. Each row proves one loop's place in the number: the measured value next to
 * a small bar with the threshold marked (so "above / below the limit" is seen, not only read), the window it was judged on,
 * the verdict, the inputs to check next and the links to the evidence. A table on wide screens; each row becomes a labelled
 * card below 900 px (CSS), so nothing scrolls sideways on a phone.
 * CHG-132: each fact once in a row. A measure every row shares is named in the column heading, and the column goes when
 * the verdict already says all it would.
 * CHG-155 (owner review): the loop column holds the tag only; a limit every row shares joins the heading; the verdict column
 * goes for a KPI whose rule fixes it (Stale, Never evaluated); "Also check" goes when no row has anything; times are short.
 * CHG-226: a loop kept at its last stored result says so in its Window cell, "Last stored result · 23 Nov · 10:15"; when the
 * window time is the same minute, the label takes its place, so the time is said once. CHG-455: no label on a row of the page's own
 * time (`pageTime`, "Last calculated …" beside the 12h / 24h switch).
 * CHG-379 (loop types Phase 6B round 2a): a "Cascade" column after Loop, only when a row is a cascade member (KpiPairCell).
 * CHG-387 (round 2b): a "Structure" column after it, only when a row is a ratio / split range / override / feedforward member
 * (KpiStructureCell; the membership from the page's shared structure list).
 * CHG-433 (loop types R02): the measured cell's tooltip names the normal-mode basis (required / known / unknown time) when
 * the row carries it.
 */
import React from 'react';
import { Link as RouterLink } from 'react-router-dom';
import type { FleetKpiDeciding, FleetKpiKey, FleetKpiRow } from '../../../api/cpm/fleetKpis';
import { TonePill, type CpmTone } from '../shared';
import { fmtWhen } from '../blocks/whenText';
import { normalModeDetailTip } from '../looptypes/r02Words';
import { ageText } from '../verdictAge';
import { storedAtShownTime, storedUnlessShown, type ShownTime } from '../storedResult';
import { KpiPairCell, hasPairRows } from './KpiPairCell';
import { KpiStructureCell, hasTypedRows, type TypedOf } from './KpiStructureCell';
import { commonLimit, commonMeasure, contextText, decidingNumber, decidingText, decidingValue, proofLinks, verdictText } from './kpiProof';

/** KPIs whose rule fixes every row's verdict: the KPI's own name already says it. */
const SAME_VERDICT = new Set<FleetKpiKey>(['stale', 'never-evaluated', 'bar-stale', 'bar-never-evaluated']);

/** Value and threshold on one 0–100 scale (fractions and scores); null when there is no scale to draw. */
export function meterOf(d: FleetKpiDeciding): { value: number; threshold: number } | null {
  if (!d.measured || d.value == null || d.threshold == null) return null;
  if (d.unit === 'fraction') return { value: Math.min(100, Math.max(0, d.value * 100)), threshold: d.threshold * 100 };
  if (d.unit === 'score') return { value: Math.min(100, Math.max(0, d.value)), threshold: d.threshold };
  return null;
}

const verdictTone = (r: FleetKpiRow): CpmTone =>
  r.state !== 'Assessed' ? 'muted' : r.outcome === 'Finding' ? 'bad' : r.outcome === 'Acceptable' ? 'good' : r.outcome === 'SymptomOnly' ? 'warn' : 'muted';

const Meter: React.FC<{ d: FleetKpiDeciding }> = ({ d }) => {
  const m = meterOf(d);
  if (!m) return null;
  return (
    <span className="cpm-kpimeter" aria-hidden>
      <span className="cpm-kpimeter__fill" style={{ width: `${m.value}%` }} />
      <span className="cpm-kpimeter__mark" style={{ left: `${m.threshold}%` }} />
    </span>
  );
};

/**
 * The window the row was judged on: its time short with its age under it, then the stored-result label when the row is one.
 * The age stays with the time it is the age of; when the label names that same minute it takes the time's place.
 */
const WindowCell: React.FC<{ r: FleetKpiRow; pageTime?: ShownTime }> = ({ r, pageTime }) => {
  const stored = storedUnlessShown(r, pageTime);
  if (!r.windowEnd && !stored) return <>none yet</>;
  const time = r.windowEnd && !(stored && storedAtShownTime(r, r.windowEnd)) ? fmtWhen(r.windowEnd) : null;
  const age = r.windowEnd && r.ageSeconds != null && r.deciding.unit !== 'seconds'
    ? <span className="cpm-kpi-table__sub">{ageText(r.ageSeconds * 1000)}</span> : null;
  const label = stored && <span className="cpm-kpi-table__sub">{stored}</span>;
  return time ? <><span className="cpm-kpi-table__when">{time}</span>{age}{label}</> : <>{label}{age}</>;
};

export const KpiRowsTable: React.FC<{ rows: FleetKpiRow[]; kpi: FleetKpiKey; typedOf?: TypedOf; pageTime?: ShownTime }> = ({ rows, kpi, typedOf, pageTime }) => {
  const measure = commonMeasure(rows);
  const limit = measure ? commonLimit(rows) : null;
  const measuredHead = measure ? (limit ? `${measure} · ${limit}` : measure) : 'Measured';
  const showMeasured = rows.some(r => decidingText(r) !== verdictText(r));
  const showVerdict = !SAME_VERDICT.has(kpi);
  const context = rows.map(r => contextText(r, r.rowKey ?? kpi));
  const showContext = context.some(Boolean);
  const showPair = hasPairRows(rows);
  const showTyped = hasTypedRows(rows, typedOf);
  const measured = (r: FleetKpiRow) => (!measure ? decidingText(r) : limit ? decidingNumber(r) ?? decidingValue(r) : decidingValue(r));
  return (
    <table className={`cpm-table cpm-kpi-table${showPair || showTyped ? ' cpm-kpi-table--pair' : ''}`} aria-label="Loops behind this KPI">
      <thead>
        <tr>
          <th scope="col">Loop</th>
          {showPair && <th scope="col">Cascade</th>}
          {showTyped && <th scope="col">Structure</th>}
          {showMeasured && <th scope="col">{measuredHead}</th>}
          {showVerdict && <th scope="col">Verdict</th>}
          <th scope="col">Window</th>
          {showContext && <th scope="col">Also check</th>}
          <th scope="col">Proof</th>
        </tr>
      </thead>
      <tbody>
        {rows.map((r, i) => (
          <tr key={r.loopId}>
            <td data-label="Loop"><strong>{r.loopId}</strong></td>
            {showPair && <td data-label="Cascade"><KpiPairCell pair={r.pair} closure={kpi !== 'cascade-open'} /></td>}
            {showTyped && <td data-label="Structure"><KpiStructureCell membership={typedOf?.(r.loopId)} structure={r.structure} /></td>}
            {showMeasured && (
              <td data-label={measuredHead}>
                <span className={`cpm-kpi-table__measured${measure ? ' cpm-kpi-table__when' : ''}`}
                  title={normalModeDetailTip(r.normalModeDetail) ?? undefined /* CHG-433 */}>{measured(r)}</span>
                <Meter d={r.deciding} />
              </td>
            )}
            {showVerdict && <td data-label="Verdict"><TonePill tone={verdictTone(r)}>{verdictText(r)}</TonePill></td>}
            <td data-label="Window"><WindowCell r={r} pageTime={pageTime} /></td>
            {showContext && <td data-label="Also check" className="cpm-kpi-table__context">{context[i] || '—'}</td>}
            <td data-label="Proof">
              <span className="cpm-kpi-table__links">
                {proofLinks(r, r.rowKey ?? kpi).map(l => (
                  <RouterLink key={l.label} className="cpm-link" to={l.href} title={l.title}>{l.label} ↗</RouterLink>
                ))}
              </span>
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  );
};

export default KpiRowsTable;
