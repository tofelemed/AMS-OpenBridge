/**
 * CHG-085 (KPI redesign): per-KPI presentation facts — its OpenBridge icon, which direction is better, the formula in one
 * line, and the threshold in words. Pure (tested); the numbers come from cplm-api `GET /fleet/kpis`.
 * Formulas mirror kpi_calculation_logic/KPI-LOGIC.md section 3.2.
 */
import type React from 'react';
import { ObiSpeedGood } from '@oicl/openbridge-webcomponents-react/icons/icon-speed-good';
import { ObiAuto } from '@oicl/openbridge-webcomponents-react/icons/icon-auto';
import { ObiManual } from '@oicl/openbridge-webcomponents-react/icons/icon-manual';
import { ObiWave } from '@oicl/openbridge-webcomponents-react/icons/icon-wave';
import { ObiBoltGoogle } from '@oicl/openbridge-webcomponents-react/icons/icon-bolt-google';
import { ObiLimitsOutsideOver } from '@oicl/openbridge-webcomponents-react/icons/icon-limits-outside-over';
import { ObiAlarmSignalFail } from '@oicl/openbridge-webcomponents-react/icons/icon-alarm-signal-fail';
import { ObiHistoryGoogle } from '@oicl/openbridge-webcomponents-react/icons/icon-history-google';
import { ObiPending } from '@oicl/openbridge-webcomponents-react/icons/icon-pending';
import { ObiLinkRemove } from '@oicl/openbridge-webcomponents-react/icons/icon-link-remove';
import { ObiLink } from '@oicl/openbridge-webcomponents-react/icons/icon-link';
import { ValveIcon } from './kpiIcons';
import { cardOf } from './fleetKpiView';
import type { FleetKpiBasis, FleetKpiFigure, FleetKpiKey } from '../../../api/cpm/fleetKpis';

export interface KpiMeta {
  Icon: React.ComponentType;
  formula: string;
  threshold: (b: FleetKpiBasis) => string;
}

const pc = (v: number) => `${Math.round(v * 100)} %`;

const CARD_META = {
  acceptable: { Icon: ObiSpeedGood,
    // CHG-093 (SME review 2 #12): no fault identified is a diagnosis; acceptable control needs its own performance criteria
    formula: 'count(no fault identified ∧ AUTO ≥ normal-mode limit ∧ time at OP limit ≤ saturation limit ∧ G3 pass ∧ G4 not strong) ÷ monitored loops',
    threshold: b => `No fault · AUTO ≥ ${pc(b.normalModeMin)} · at limit ≤ ${pc(b.saturationMax)} · good-error share ≥ floor (G3) · effort not strong (G4)` },
  'normal-mode': { Icon: ObiAuto,
    formula: 'count(AUTO % ≥ limit) ÷ loops with a measured mode;  AUTO % = time in AUTO or CASCADE ÷ window time',
    threshold: b => `AUTO / CASCADE ≥ ${pc(b.normalModeMin)} of the window` },
  // CHG-089: loops operated by hand most of the window
  'manual-mode': { Icon: ObiManual,
    formula: 'count(MANUAL % ≥ limit) ÷ loops with a measured manual share;  MANUAL % = time in MANUAL ÷ window time',
    threshold: b => `MANUAL ≥ ${pc(b.manualModeMin ?? 0.5)} of the window` },
  'out-of-mode': { Icon: ObiAuto,
    formula: 'count(AUTO % < limit) ÷ loops with a measured mode',
    threshold: b => `AUTO / CASCADE < ${pc(b.normalModeMin)} of the window` },
  oscillating: { Icon: ObiWave,
    formula: 'count(diagnosis ∈ {SUSPECTED, CONFIRMED}_OSCILLATION) ÷ assessed loops',
    threshold: () => 'Suspected or confirmed (evidence ≥ 75)' },
  valve: { Icon: ValveIcon,
    formula: 'count(diagnosis ∈ {SUSPECTED, CONFIRMED}_FINAL_ELEMENT_NONLINEARITY) ÷ assessed loops',
    threshold: () => 'Suspected or confirmed stiction / backlash' },
  effort: { Icon: ObiBoltGoogle,
    formula: 'count(diagnosis ∈ {SUSPECTED, CONFIRMED}_EXCESSIVE_EFFORT) ÷ assessed loops',
    // CHG-457: the score is this ratio ÷ 8, so 75 is reached at 6
    threshold: () => 'Suspected or confirmed: valve movement ≥ 6 × the PV movement, in % of range' },
  saturated: { Icon: ObiLimitsOutsideOver,
    formula: 'count(time with OP fully open or closed ÷ window time > limit) ÷ loops with a measured OP',
    threshold: b => `> ${pc(b.saturationMax)} of the window at an OP limit` },
  'not-assessable': { Icon: ObiAlarmSignalFail,
    formula: 'count(fresh window INSUFFICIENT_DATA or EXCLUDED_*) ÷ monitored;  completeness = samples ÷ (window ÷ grid)',
    threshold: b => `Completeness < ${pc(b.g0CompletenessMin)}, bad quality ≥ ${pc(b.g0BadQualityMax)}, or excluded` },
  stale: { Icon: ObiHistoryGoogle,
    formula: 'count(newest result older than the freshness limit) ÷ monitored loops',
    threshold: b => `No result for > ${Math.round(b.freshSeconds / 60)} min` },
  'never-evaluated': { Icon: ObiPending,
    formula: 'count(no result at all) ÷ monitored loops',
    threshold: () => 'No result yet' },
  // CHG-376 (loop types Phase 6B round 2a; cplm-api Phase 4 CHG-341 / CHG-342): present only when the scope has them
  'cascade-open': { Icon: ObiLinkRemove,
    formula: 'count(cascades with closed time ÷ known time < limit) ÷ measured cascades;  one per cascade, on the slave loop',
    threshold: () => 'Closed < 95 % of the time its state was known' },
  'counted-on-partner': { Icon: ObiLink,
    formula: 'count(cascade members whose problem the engine counted on the partner loop) ÷ assessed loops',
    threshold: () => 'The pair’s problem is counted once, on the other loop' },
} satisfies Partial<Record<FleetKpiKey, KpiMeta>>;

/** CHG-456: a detected list has its card's icon and formula, with the weaker bands. */
const detected = (card: KpiMeta): KpiMeta => ({
  Icon: card.Icon, formula: card.formula.replace('{SUSPECTED, CONFIRMED}', '{DETECTED, CLASSIFIED}'),
  threshold: () => 'Detected: score 35 to 74, or found in one window so far',
});

export const KPI_META: Partial<Record<FleetKpiKey, KpiMeta>> = {
  ...CARD_META,
  'oscillating-detected': detected(CARD_META.oscillating),
  'valve-detected': detected(CARD_META.valve),
  'effort-detected': detected(CARD_META.effort),
};

export const basisShort = (b: FleetKpiBasis): string => `Newest result ≤ ${Math.round(b.freshSeconds / 60)} min old`;

/** CHG-127: what the icon's colour says. Blue is mode, amber a problem, slate no data; green only when a loop really performs. */
export type KpiIconTone = 'good' | 'mode' | 'warn' | 'none';
const ICON_TONE: Partial<Record<FleetKpiKey, KpiIconTone>> = {
  'normal-mode': 'mode', 'manual-mode': 'mode', oscillating: 'warn', valve: 'warn', effort: 'warn', saturated: 'warn', stale: 'warn',
  'cascade-open': 'warn',   // CHG-376
};
export const kpiIconTone = (f: Pick<FleetKpiFigure, 'key' | 'count'>): KpiIconTone =>
  (f.key === 'acceptable' ? (f.count > 0 ? 'good' : 'none') : ICON_TONE[cardOf(f.key)] ?? 'none');
