/**
 * CHG-082 / KPI Phase 3: the words of the proof — why a loop is in a KPI, read from the drill-down row the server built
 * with the same classification as the tile. Pure (unit-tested). Rules and references: kpi_calculation_logic/KPI-LOGIC.md.
 */
import { sameInstant } from '../evidence/useWindowAt';
import type { FleetKpiKey, FleetKpiRow } from '../../../api/cpm/fleetKpis';
import { ageText } from '../verdictAge';
import { diagnosisLabel } from '../vocabulary';
import { calculationsHref, explorerHref, historicalHref, windowsHref } from '../cpaHref';
import { cardOf, reasonLabel } from './fleetKpiView';

const NO_FAULT = new Set(['NO_CALL', 'INSUFFICIENT_EVIDENCE']);
const percent = (v: number) => `${Math.round(v * 1000) / 10} %`;

/** "62 %": the value that put this loop here, on its own; null when it was not measured. */
export function decidingNumber(row: FleetKpiRow): string | null {
  const d = row.deciding;
  if (!d.measured || d.value == null) return null;
  return d.unit === 'fraction' ? percent(d.value) : d.unit === 'seconds' ? ageText(d.value * 1000).replace(/ ago$/, '')
    : `${Math.round(d.value)}`;
}

/** "below 95 %": where the value sits against its threshold; '' when there is no value or no threshold. */
export function decidingLimit(row: FleetKpiRow): string {
  const d = row.deciding;
  if (!d.measured || d.value == null || d.threshold == null) return '';
  const threshold = d.unit === 'fraction' ? percent(d.threshold) : d.unit === 'seconds' ? `${Math.round(d.threshold / 60)} min` : `${Math.round(d.threshold)}`;
  const cmp: Record<string, string> = { '>=': 'at or above', '>': 'above', '<': 'below', '<=': 'at or below' };
  // the comparator states the rule the value meets (e.g. AUTO >= 95 %); a value that fails it reads as the opposite
  const meets = d.comparator === '>=' ? d.value >= d.threshold : d.comparator === '>' ? d.value > d.threshold
    : d.comparator === '<' ? d.value < d.threshold : d.value <= d.threshold;
  const word = meets ? cmp[d.comparator] : ({ '>=': 'below', '>': 'at or below', '<': 'at or above', '<=': 'above' } as Record<string, string>)[d.comparator];
  return `${word} ${threshold}`;
}

/** "62 % — below 95 %": the value that put this loop here, against its threshold. */
export function decidingValue(row: FleetKpiRow): string {
  const value = decidingNumber(row);
  if (value == null) return row.deciding.label === 'State' ? stateText(row) : 'not measured';
  const limit = decidingLimit(row);
  return limit ? `${value} — ${limit}` : value;
}

/** CHG-155: the limit when every row sits on the same side of the same threshold, so the column heading says it once. */
export function commonLimit(rows: FleetKpiRow[]): string | null {
  const limit = rows[0] ? decidingLimit(rows[0]) : '';
  return limit && rows.every(r => decidingLimit(r) === limit) ? limit : null;
}

/** "Time in AUTO / CASCADE 62 % — below 95 %": the same, with the name of the measure. */
export function decidingText(row: FleetKpiRow): string {
  // CHG-379: a loop counted on its partner has no measure of its own here - the verdict says it once ("Counted on <loop>")
  if (row.outcome === 'CountedOnPartner') return verdictText(row);
  const { label, measured, value } = row.deciding;
  if (measured && value != null) return `${label} ${decidingValue(row)}`;
  return label === 'State' ? stateText(row) : `${label}: not measured`;
}

/** CHG-132: the name of the measure when every row shares it, so the column heading says it once. */
export function commonMeasure(rows: FleetKpiRow[]): string | null {
  const label = rows[0]?.deciding.label;
  return label && label !== 'State' && rows.every(r => r.deciding.label === label) ? label : null;
}

export function stateText(row: FleetKpiRow): string {
  switch (row.state) {
    case 'NeverEvaluated': return 'No result yet';
    case 'Stale': return `Newest result ${row.ageSeconds != null ? ageText(row.ageSeconds * 1000) : 'old'}`;
    case 'NotAssessable': return `Not assessable — ${reasonLabel(row.reason)}`;
    default: return NO_FAULT.has(row.diagnosis ?? '') ? 'No fault identified' : row.diagnosis ? diagnosisLabel(row.diagnosis) : 'Assessed';
  }
}

/** The verdict as a word, with its evidence score only when there is a verdict. */
export function verdictText(row: FleetKpiRow): string {
  // CHG-132: the age is in the Measured column and the Window column, so the verdict is the one word
  if (row.state === 'Stale') return 'Stale';
  if (row.state !== 'Assessed') return stateText(row);
  // CHG-376 (Phase 4 CHG-342): judged, the pair's problem counted once on the partner - never "poor", never "not assessable"
  if (row.outcome === 'CountedOnPartner') return row.pair?.countedOnLoopId ? `Counted on ${row.pair.countedOnLoopId}` : 'Counted on the partner loop';
  // NO_CALL / INSUFFICIENT_EVIDENCE are verdicts — judged, no fault reached the evidence threshold — never "not evaluated"
  const word = NO_FAULT.has(row.diagnosis ?? '') ? 'No fault identified' : row.diagnosis ? diagnosisLabel(row.diagnosis) : '—';
  return row.evidenceScore != null ? `${word} · evidence ${row.evidenceScore}` : word;
}

/** CHG-093 (SME review 2 #12): the performance criterion a no-fault loop missed, in words. */
export const LIMIT_WORD: Record<string, string> = {
  OUT_OF_MODE: 'out of normal mode',
  SATURATED: 'at an OP limit',
  G3_BELOW_FLOOR: 'good-error share below the floor (G3)',
  G3_NOT_EVALUATED: 'good-error share not evaluated (G3)',
  G4_STRONG: 'strong actuator activity (G4)',
};

/** The inputs a reviewer checks next for this KPI (never a 0 for a value that was not measured). */
export function contextText(row: FleetKpiRow, key: FleetKpiKey): string {
  const kpi = cardOf(key);   // CHG-456: a detected list is checked on the same inputs as its card
  const i = row.inputs;
  const parts: string[] = [];
  const p = (label: string, v?: number | null) => { if (v != null) parts.push(`${label} ${percent(v)}`); };
  if (kpi === 'oscillating') {
    parts.push(i.periodS != null ? `period ${Math.round(i.periodS)} s` : `period not measured${i.periodStatus ? ` (${i.periodStatus.toLowerCase().replace(/_/g, ' ')})` : ''}`);
    if (i.acfRegularity != null) parts.push(`regularity ${i.acfRegularity.toFixed(2)}`);
  } else if (kpi === 'saturated') {
    parts.push(`limits: ${i.limitSource === 'FALLBACK_0_100' ? '0–100 % fallback (no OP range registered)' : i.limitSource ? 'registered OP range' : 'basis not reported'}`);
    if (i.satLimitDwellS != null) parts.push(`longest dwell ${Math.round(i.satLimitDwellS / 60)} min`);
  } else if (kpi === 'effort') {
    if (i.effortRatio != null) parts.push(`effort ratio ${i.effortRatio.toFixed(2)}`);
    // CHG-433 (loop types R02): a cascade master's output is the slave's set point, so its travel is demand, not valve movement
    if (i.travelPerDay != null) parts.push(`${row.pair?.role === 'MASTER' ? 'slave demand movement' : 'OP travel'} ${Math.round(i.travelPerDay)} %/day`);
    if (i.reversalsPerHour != null) parts.push(`${i.reversalsPerHour.toFixed(1)} reversals/h`);
  } else if (kpi === 'valve') {
    parts.push(`G14 ${i.g14State ? i.g14State.toLowerCase().replace(/_/g, ' ') : 'not reported'}`);
  } else if (kpi === 'not-assessable') {
    if (i.sampleCount != null && i.expectedSampleCount != null)
      parts.push(`${Math.round(i.sampleCount)} of ${Math.round(i.expectedSampleCount)} samples`);
    if (i.maxGapS != null && i.maxGapS >= 60) parts.push(`longest gap ${Math.round(i.maxGapS / 60)} min`);
    p('bad quality', i.badQualityPct);
  } else if (kpi === 'acceptable' || kpi === 'no-fault-limited') {
    if (row.limitedBy?.length) parts.push(`limited by: ${row.limitedBy.map(l => LIMIT_WORD[l] ?? l.toLowerCase().replace(/_/g, ' ')).join(', ')}`);
    p('good-error', i.goodErrorPct);
    if (i.g4Status) parts.push(`G4 ${i.g4Status.toLowerCase().replace(/_/g, ' ')}`);
    p('manual', i.manualPct);
  } else if (kpi === 'assessed') {
    // Task 7: the two Performance figures this list proves; a value that was not measured is left out, never a 0
    p('good-error', i.goodErrorPct);
    if (i.errorPctOfSpan != null) parts.push(`error ${(Math.round(i.errorPctOfSpan * 10) / 10).toFixed(1)} % of span`);
  } else if (kpi === 'periodic') {
    parts.push(row.family === 'FINAL_ELEMENT_NONLINEARITY' ? `valve nonlinearity, G14 ${i.g14State ? i.g14State.toLowerCase().replace(/_/g, ' ') : 'not reported'}`
      : i.periodS != null ? `period ${Math.round(i.periodS)} s` : 'period not measured');
  } else if (kpi === 'normal-mode' || kpi === 'out-of-mode' || kpi === 'manual-mode') {
    p('manual', i.manualPct);
  }
  // the last REAL judgement before this window, as context — not an exclusion, not the same window again
  const lv = row.lastVerdict;
  if (lv && row.state !== 'Assessed' && !lv.diagnosis.startsWith('EXCLUDED') && !sameInstant(lv.windowEnd, row.windowEnd))
    parts.push(`last verdict ${diagnosisLabel(lv.diagnosis)}${lv.windowEnd ? `, ${ageText(Date.now() - Date.parse(lv.windowEnd))}` : ''}`);
  return parts.join(' · ');
}

export interface ProofLink { label: string; href: string; title: string }

/** Where the number is proven for this loop: the loop, its evaluated window, the formula, the raw signals. */
/** CHG-092 (SME 2 #9): the calculation that proves each KPI (opened directly on the Calculations page). */
const KPI_METRIC: Partial<Record<FleetKpiKey, string>> = {
  acceptable: 'CPLM-014', 'normal-mode': 'CPLM-003', 'out-of-mode': 'CPLM-003', 'manual-mode': 'CPLM-003',
  'no-fault-limited': 'CPLM-003', oscillating: 'CPLM-030', valve: 'CPLM-050', effort: 'CPLM-020', 'not-assessable': 'CPLM-001',
};

export function proofLinks(row: FleetKpiRow, kpi?: FleetKpiKey): ProofLink[] {
  const end = row.windowEnd ?? null;
  // CHG-089: the trend covers the row's own window (12 h or 24 h), not always 24 h
  const hours = row.windowKind === '12h' ? 12 : 24;
  const from = end ? new Date(Date.parse(end) - hours * 3600_000).toISOString() : null;
  const links: ProofLink[] = [
    { label: 'Loop', href: explorerHref(row.loopId, { tab: 'Summary', kind: row.windowKind }), title: `${row.loopId} in the Loop Explorer` },
  ];
  if (end) links.push({ label: 'Window', href: windowsHref(row.loopId, { profile: row.windowKind, window: end }),
    title: 'The evaluated window in the Window Inspector: data qualification and every gate' });
  if (row.state === 'Assessed' || row.state === 'NotAssessable')
    links.push({ label: 'Calculations', href: calculationsHref(row.loopId, { kind: row.windowKind, metric: kpi ? KPI_METRIC[cardOf(kpi)] : null }),
      title: 'The metric behind this KPI, on the same window, with its formula and history' });
  if (end) links.push({ label: 'Trend', href: historicalHref(row.loopId, { from, to: end }),
    title: 'PV, SP, OP and mode over the evaluated window (Historical)' });
  return links;
}

const DETECTED_WHY = 'An early sign: not counted on the card until it becomes a finding.';   // CHG-456

/** Why this KPI exists and where its rule comes from (KPI-LOGIC.md section 3.2 / 6). */
export const KPI_WHY: Partial<Record<FleetKpiKey, string>> = {
  acceptable: 'The headline of control-loop monitoring: loops judged with no fault, on qualified data, in their normal mode, not at an OP limit, with the good-error share at or above the profile floor (G3) and no strong actuator activity (G4). No fault identified is a diagnosis; acceptable control needs its own performance criteria (Desborough & Miller 2002; Bauer et al. 2016).',
  'normal-mode': 'A loop out of its normal mode is not controlling. More than 5 % of the time out of design mode counts as out of mode; target: fewer than 10 % of loops out of mode (Emerson loop-performance guidance; Bayer / PlantTriage).',
  'out-of-mode': 'Loops that spent more than 5 % of the window outside AUTO / CASCADE (Emerson; Bayer / PlantTriage).',
  'manual-mode': 'Loops run by hand for half the window or more: the controller is not in charge, so its tuning cannot be judged and the operator carries the load (service factor, Emerson; Bayer / PlantTriage). A loop in MANUAL for a short task is not counted.',
  oscillating: 'Oscillation is among the most common loop defects (Ender 1993; Hägglund 1995). Counted only when suspected or confirmed (evidence ≥ 75), as an alarm would be (ISA-18.2).',
  valve: 'Valve stiction / backlash is a frequent root cause of oscillation and the one maintenance acts on (Horch 1999; Choudhury, Shah & Thornhill 2008). Without valve position it stops at suspected.',
  effort: 'Excessive OP travel and reversals wear the final element (standard CPM wear indicators).',
  saturated: 'A loop at its OP limit has no authority, whatever its tuning. More than 10 % of the time fully open or closed (Bayer / PlantTriage).',
  'not-assessable': 'The window could not be judged — reported with its cause, never as 0 (NAMUR NE 107; GUM).',
  stale: 'No new result for more than 1 h (four missed 15-minute evaluations): the pipeline or the feed stopped (OPC UA "last usable value").',
  'never-evaluated': 'Monitored but never evaluated: an onboarding or signal-mapping gap.',
  // CHG-376 (loop types Phase 6B round 2a)
  'cascade-open': 'A cascade that should be closed works only when the slave follows the master. Counted once per cascade, on the slave loop, when it was closed less than 95 % of the time its state was known (time with no data from one of the loops is left out).',
  'counted-on-partner': 'A cascade pair has one problem: the engine counts it on the loop that causes it. The other loop is judged too, but its problem is not counted a second time.',
  finding: 'Suspected or confirmed findings of any family.',
  symptom: 'Detected or classified symptoms: evidence below 75, listed but not counted as findings.',
  'no-fault-limited': 'No fault identified, but a performance criterion was missed — out of normal mode more than 5 % of the window, at an OP limit more than 10 %, good-error share below the floor or not evaluated (G3), or strong actuator activity (G4) — so not counted as performing acceptably.',
  assessed: 'Loops whose fresh window was judged.',
  periodic: 'Assessed loops whose current diagnosis is an oscillation or a valve (final-element) family, at detected or any stronger band.',
  capability: 'Valve loops where the valve position is expected but its tag is not mapped: a valve fault there needs an approved test record to be confirmed. A registry fact, so stale loops count too.',
  all: 'Every monitored loop in scope.',
  'oscillating-detected': DETECTED_WHY, 'valve-detected': DETECTED_WHY, 'effort-detected': DETECTED_WHY,
};
