/**
 * CHG-082 / KPI Phase 2: how the Overview shows the fleet KPIs (cplm-api `GET /fleet/kpis`). Pure, so order, groups, tones
 * and wording are unit-tested. The numbers are the server's; this only arranges them. Rules: kpi_calculation_logic/KPI-LOGIC.md.
 *
 * ISA-101: colour only where it means something — green for loops performing acceptably, amber for conditions that need a
 * look and for a stopped pipeline (stale, same amber as its bar segment); red stays for findings in the bar; zero counts are muted. Every tile names its denominator.
 */
import type { FleetKpiFigure, FleetKpiKey, FleetKpis } from '../../../api/cpm/fleetKpis';
import type { CpmTone } from '../shared';

export interface KpiGroup { id: 'headline' | 'conditions' | 'coverage'; title: string; keys: FleetKpiKey[] }

/** Tiles in three rows: how the fleet performs, what is wrong, and what could not be judged. */
export const KPI_GROUPS: KpiGroup[] = [
  // CHG-089: "In auto mode" (normal-mode) and the new "In manual mode" side by side
  { id: 'headline', title: 'How the fleet performs', keys: ['acceptable', 'normal-mode', 'manual-mode'] },
  { id: 'conditions', title: 'What needs a look', keys: ['oscillating', 'valve', 'effort', 'saturated'] },
  { id: 'coverage', title: 'What could not be judged', keys: ['not-assessable', 'stale', 'never-evaluated'] },
];

export const pct = (count: number, denominator: number): number =>
  denominator > 0 ? Math.round((count / denominator) * 100) : 0;

export function kpiTone(f: FleetKpiFigure, outOfModeTarget = 0.10): CpmTone {
  if (f.key === 'acceptable') return f.count > 0 ? 'good' : 'muted';
  if (f.key === 'normal-mode') {
    if (f.denominator === 0) return 'muted';
    // Emerson guidance: fewer than 10 % of loops out of mode
    return (f.denominator - f.count) / f.denominator < outOfModeTarget ? 'good' : 'warn';
  }
  if (f.count === 0) return 'muted';
  if (f.key === 'never-evaluated') return 'muted';
  return 'warn';
}

/** "of 160 assessed loops" — the denominator is always named, so a % can be checked. */
export const denominatorText = (f: FleetKpiFigure): string => `of ${f.denominator} ${f.denominatorLabel}`;

const REASON: Record<string, string> = {
  INCOMPLETE_DATA: 'incomplete data',
  BAD_QUALITY: 'bad quality',
  DATA_QUALIFICATION: 'data not qualified',
  MANUAL_MODE: 'manual mode',
  OUTSIDE_OPERATING_REGION: 'outside operating region',
  INSTRUMENT_HEALTH: 'instrument fault',
  SENSOR_FAULT: 'sensor fault',
  NOT_YET_JUDGED: 'not yet judged',
  EXCLUDED_OTHER: 'excluded',
  // CHG-376 (Phase 4 CHG-340): a cascade member's role exclusions are reasons of their own
  WAITING_FOR_SLAVE: 'waiting for the slave',
  BYPASSED: 'bypassed (master drives the valve)',
  NOT_CONTROLLING: 'not controlling',
  COUNTED_ON_PARTNER: 'counted on the partner loop',
  // CHG-387 (Phase 5): an override candidate not selected - not judged, never a fault
  NOT_SELECTED: 'not selected (judged while selected)',
};

export const reasonLabel = (r: string | null | undefined): string => (r ? REASON[r] ?? r.toLowerCase().replace(/_/g, ' ') : '');

/** The not-assessable tile's breakdown: "incomplete data 12 · manual mode 3". */
export const reasonsText = (k: FleetKpis): string =>
  k.notAssessableByReason.map(r => `${reasonLabel(r.reason)} ${r.count}`).join(' · ');

/**
 * CHG-177 (owner answer 3): the Calculation basis as How to read's "The cards", one row per rule, in the served thresholds and
 * the server's own words for each KPI's rule (cplm-api FleetKpiClassifier).
 */
export function basisRows(k: FleetKpis): Array<[term: string, meaning: string]> {
  const b = k.basis;
  return [
    ['Each monitored loop', `Counted once, from its newest ${b.windowKind} result, at most ${Math.round(b.freshSeconds / 60)} min old.`],
    ['In auto mode', `AUTO / CASCADE ≥ ${Math.round(b.normalModeMin * 100)} % of the window.`],
    ['Saturated / at limit', `OP fully open or closed > ${Math.round(b.saturationMax * 100)} % of the window.`],
    ['Findings', 'Suspected or confirmed.'],
  ];
}
