/**
 * CHG-082 / KPI Phase 2: the Overview KPIs and their drill-down (cplm-api `GET /fleet/kpis`, `GET /fleet/kpis/loops`).
 * Rules, formulas and evidence: kpi_calculation_logic/KPI-LOGIC.md. Every count here is the length of its drill-down list.
 */
import { apiJson } from '../apiFetch';
import type { CpmStructureResult, KpiNormalModeDetail } from './looptypes';
import { CPM_BASE } from './base';
import type { CpmFleetScope } from '../cpmApi';
import type { CpmStoredResult } from './storedResult';

export type FleetKpiKey =
  | 'all' | 'assessed' | 'acceptable' | 'no-fault-limited' | 'finding' | 'symptom' | 'oscillating' | 'valve' | 'effort'
  | 'normal-mode' | 'out-of-mode' | 'manual-mode' | 'saturated' | 'not-assessable' | 'stale' | 'never-evaluated'
  | 'periodic' | 'capability'   // the Performance tiles' lists
  // CHG-376 (loop types Phase 6B round 2a, cplm-api Phase 4 CHG-341 / CHG-342): present only when the scope has a measured
  // cascade / a loop counted on its partner
  | 'cascade-open' | 'counted-on-partner'
  // CHG-456: the loops behind "+N detected" on three cards
  | 'oscillating-detected' | 'valve-detected' | 'effort-detected'
  | FleetKpiBarKey;

/** CHG-127: the Overview bar's states. Each loop is in exactly one, and each lists exactly its count. */
export type FleetKpiBarKey =
  | 'bar-acceptable' | 'bar-oscillating' | 'bar-valve' | 'bar-effort' | 'bar-saturated' | 'bar-manual'
  | 'bar-not-assessable' | 'bar-stale' | 'bar-never-evaluated' | 'bar-review'
  | 'bar-counted-on-partner';   // CHG-376: only when a loop in scope is counted on its partner

/** CHG-089: a fleet scope plus the fused window the KPIs are counted on (12h default, 24h on request). */
export type FleetKpiScope = CpmFleetScope & { windowKind?: string };

export interface FleetKpiBasis {
  windowKind: string;
  /** CHG-089: the windows the server accepts (12h, 24h). */
  windows?: string[];
  freshSeconds: number;
  normalModeMin: number;
  /** CHG-089: "in manual mode" = MANUAL ≥ this share of the window. */
  manualModeMin?: number;
  saturationMax: number;
  g0CompletenessMin: number;
  g0BadQualityMax: number;
  findingBands: string[];
  symptomBands: string[];
  noFaultCodes: string[];
  reference: string;
}

export interface FleetKpiFigure {
  key: FleetKpiKey;
  label: string;
  count: number;
  denominator: number;
  denominatorLabel: string;
  rule: string;
  /** CHG-456: loops with a weaker sign of the same problem, not in `count`; on oscillating, valve and effort only (absent on an
   *  older cplm-api). Each lists as `<key>-detected`. */
  detected?: number;
}

export interface FleetKpis {
  basis: FleetKpiBasis;
  computedAt: string;
  monitored: number;
  /** CHG-170: the newest result of the window kind across the scope (null: none yet); Stale once older than basis.freshSeconds.
   *  Absent on a cplm-api before CHG-170. Read through verdictFreshness, the one rule of Overview, Performance and Pipeline Health. */
  newestResultAt?: string | null;
  /** CHG-455: the window end the performance figures stand for: the newest complete result, or after a stop the last complete
   *  picture (`lastPicture`). null = no result of this window kind; absent on a cplm-api before CHG-455. The figures
   *  not-assessable / stale / never-evaluated, `states`, `notAssessableByReason` and `newestResultAt` are always as of now. */
  pictureAt?: string | null;
  lastPicture?: boolean;
  states: { assessed: number; notAssessable: number; stale: number; neverEvaluated: number };
  notAssessableByReason: Array<{ reason: string; count: number }>;
  assessed: {
    acceptable: number; noFaultLimited: number; finding: number; symptomOnly: number; unrecognised: number;
    /** CHG-376 (Phase 4 CHG-342): judged, its problem counted once on the partner loop; absent when 0. */
    countedOnPartner?: number;
  };
  kpis: FleetKpiFigure[];
  /** CHG-127: one state per monitored loop, in bar order (they sum to `monitored`); absent on an older cplm-api. */
  segments?: FleetKpiFigure[];
  /** CHG-093 (SME review 2 #10/#11): the Performance headline over every assessed loop in scope; absent on an older cplm-api. */
  performance?: FleetPerformance;
}

/** CHG-093: fleet performance figures with their basis — every assessed loop, the exclusions counted, error as % of PV span. */
export interface FleetPerformance {
  monitored: number;
  assessed: number;
  excluded: { notAssessable: number; stale: number; neverEvaluated: number };
  goodError: { meanPct: number | null; medianPct: number | null; counted: number; notMeasured: number };
  errorOfSpan: { medianPct: number | null; counted: number; noSpan: number; notMeasured: number };
  periodic: { count: number; of: number };
}

export interface FleetKpiDeciding {
  label: string;
  value: number | null;
  threshold: number | null;
  unit: 'fraction' | 'score' | 'seconds' | '';
  comparator: string;
  measured: boolean;
}

/** CHG-226: a row may be the loop's last stored result (`lastStored`, `resultAt`, `updatingSince`; absent = not stored). */
export interface FleetKpiRow extends CpmStoredResult {
  /** CHG-127: the card whose measure explains this row; absent on an older cplm-api. */
  rowKey?: FleetKpiKey;
  loopId: string;
  displayName?: string | null;
  site?: string | null;
  area?: string | null;
  unit?: string | null;
  loopType?: string | null;
  criticality?: string | null;
  state: 'Assessed' | 'NotAssessable' | 'Stale' | 'NeverEvaluated';
  reason?: string | null;
  outcome: string;
  diagnosis?: string | null;
  band?: string | null;
  family?: string | null;
  evidenceScore?: number | null;
  windowKind: string;
  windowEnd?: string | null;
  ageSeconds?: number | null;
  deciding: FleetKpiDeciding;
  /** CHG-093 (SME review 2 #12): the performance criteria a no-fault loop misses; empty when acceptable. */
  limitedBy?: string[];
  inputs: {
    autoPct?: number | null; manualPct?: number | null; saturationPct?: number | null; limitSource?: string | null;
    satLimitDwellS?: number | null; completeness?: number | null; badQualityPct?: number | null; sampleCount?: number | null;
    expectedSampleCount?: number | null; maxGapS?: number | null; gate0Reason?: string | null; periodS?: number | null;
    periodStatus?: string | null; acfRegularity?: number | null; effortRatio?: number | null; travelPerDay?: number | null;
    reversalsPerHour?: number | null; g14State?: string | null;
    g3Status?: string | null; g4Status?: string | null; goodErrorPct?: number | null; errorPctOfSpan?: number | null;
  };
  lastVerdict?: { diagnosis: string; windowEnd?: string | null } | null;
  /** CHG-376 (Phase 4 CHG-342 / CHG-350): only on the rows of cascade members. */
  pair?: FleetKpiPair | null;
  /** CHG-387 (Phase 6B round 2b): the engine's structure object of a ratio / split range / override / feedforward member, once
   * cplm-api passes it on the row (a sibling of `pair`); absent today. */
  structure?: CpmStructureResult | null;
  /** CHG-433 (loop types R02): the normal-mode basis behind the service factor (cplm-api FleetKpiRows.Row); absent on older rows. */
  normalModeDetail?: KpiNormalModeDetail | null;
}

/** CHG-376: a cascade member's pair facts on a KPI drill-down row (cplm-api FleetKpiCascade.Pair). */
export interface FleetKpiPair {
  structureId?: string | null;
  role?: 'MASTER' | 'SLAVE' | string | null;
  partnerLoopId?: string | null;
  dominantState?: string | null;
  closedShare?: number | null;
  openShare?: number | null;
  unknownShare?: number | null;
  /** Closed share of the time the state was known; the Cascade open KPI compares it with 0.95. */
  closedOfKnown?: number | null;
  problemExists?: boolean | null;
  cause?: string | null;
  causeLoopId?: string | null;
  affectedLoopId?: string | null;
  countedOnLoopId?: string | null;
  countedHere?: boolean | null;
  ownDiagnosis?: string | null;
  ownExclusion?: string | null;
  normalMode?: string | null;
  normalModePct?: number | null;
}

export interface FleetKpiLoops {
  kpi: FleetKpiKey;
  reason?: string | null;
  basis: FleetKpiBasis;
  computedAt: string;
  figure?: FleetKpiFigure | null;
  /** CHG-455: the picture this list comes from, as in FleetKpis; absent on an older cplm-api. A row's `ageSeconds` is its true age. */
  pictureAt?: string | null;
  lastPicture?: boolean;
  /** Every loop behind the KPI in this scope (= the tile's count); `matched` after the search. */
  total: number;
  matched: number;
  page: number;
  pageSize: number;
  rows: FleetKpiRow[];
}

const scoped = (scope?: FleetKpiScope) => {
  const p = new URLSearchParams();
  if (scope?.site) p.set('site', scope.site);
  if (scope?.area) p.set('area', scope.area);
  if (scope?.unit) p.set('unit', scope.unit);
  if (scope?.windowKind) p.set('windowKind', scope.windowKind);   // CHG-089 (server default 12h)
  return p;
};

export const getFleetKpis = (scope?: FleetKpiScope, signal?: AbortSignal) => {
  const p = scoped(scope);
  return apiJson<FleetKpis>(`${CPM_BASE}/fleet/kpis${p.size ? `?${p}` : ''}`, { signal });
};

export const getFleetKpiLoops = (
  q: { kpi: FleetKpiKey; reason?: string | null; q?: string; page?: number; pageSize?: number; asOf?: string | null } & FleetKpiScope,
  signal?: AbortSignal,
) => {
  const p = scoped(q);
  p.set('kpi', q.kpi);
  if (q.reason) p.set('reason', q.reason);
  if (q.q) p.set('q', q.q);
  if (q.asOf) p.set('asOf', q.asOf);   // a trend day: the loops that day's point counted
  p.set('page', String(q.page ?? 1));
  p.set('pageSize', String(q.pageSize ?? 50));
  return apiJson<FleetKpiLoops>(`${CPM_BASE}/fleet/kpis/loops?${p}`, { signal });
};

/**
 * KPI Phase 5 / CHG-102 Phase 6: one point per plant day (in `plantDay.zone`: local, UTC or Iran) — every figure as it
 * stood at the day's end (the next plant midnight; same rules). Up to 3 years: stored days come from the daily KPI table, recent days not yet stored are
 * classified live, older days never stored are empty ("no data").
 */
export interface FleetKpiTrendPoint {
  /** The exact instant classified; GET loops?asOf= of it lists that point's loops. */
  asOf: string;
  /** The plant day (yyyy-MM-dd, in the plant zone) the point stands for (today's live point included); absent on an older cplm-api. */
  day?: string | null;
  /** Where the point came from: the daily table, a live classification, or nothing kept for that day. */
  source?: 'daily' | 'live' | 'none';
  /** Today's point = the cards' live snapshot; its list is the live list (no asOf). */
  isNow?: boolean;
  monitored: number;
  assessed: number;
  kpis: Array<{ key: FleetKpiKey; count: number; denominator: number }>;
}

/** CHG-102: the zone plant days are counted in (Cpm:PlantTimeZone): setting local | UTC | IR | ..., zone id, offset "+03:30".
 *  CHG-106: dayStart = the local time the day starts ("06:00" on shift days; older cplm-api: absent = midnight). */
export interface FleetKpiPlantDay { setting: string; zone: string; utcOffset: string; dayStart?: string }

export interface FleetKpiTrend {
  basis: FleetKpiBasis; days: number; anchor: string; points: FleetKpiTrendPoint[];
  /** Absent on a cplm-api older than the plant-zone setting (those days are UTC). */
  plantDay?: FleetKpiPlantDay;
}

/** CHG-102: the trend ranges /cpm/kpi offers (days; the server keeps 3 years and clamps to 1095). */
export const KPI_TREND_RANGES = [
  { days: 14, label: '14 d' },
  { days: 90, label: '90 d' },
  { days: 365, label: '1 y' },
  { days: 1095, label: '3 y' },
] as const;

export const getFleetKpiTrend = (scope?: FleetKpiScope, days = 14, signal?: AbortSignal) => {
  const p = scoped(scope);
  p.set('days', String(days));
  return apiJson<FleetKpiTrend>(`${CPM_BASE}/fleet/kpis/trend?${p}`, { signal });
};
