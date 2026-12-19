/**
 * CHG-432 / CHG-433 (loop types R02 screens): reads the R02 fields of a gate row (gates/latest, gate history, the window
 * summary) whatever name cplm-api serves them under - the camel-case key it adds beside `cascade` (normalModeDetail, statBasis,
 * opTravelMeaning, healthLanes) or the engine's own snake-case name (normal_mode_detail, stat_basis, op_travel_meaning,
 * health_lanes). Every reader answers null on an absent, null or malformed value, so a page on an older cplm-api or an older
 * engine shows exactly what it showed before (owner rule: degrade quietly).
 */
import type { CpmHealthLanes, GateEligibility, HealthLaneShare, HealthMaskSpan, NormalModeDetailRaw } from '../../../api/cpm/looptypes';

type Row = object | null | undefined;

function field(row: Row, ...names: string[]): unknown {
  if (!row || typeof row !== 'object') return undefined;
  const r = row as Record<string, unknown>;
  for (const n of names) if (r[n] !== undefined && r[n] !== null) return r[n];
  return undefined;
}
const obj = <T>(v: unknown): T | null => (v && typeof v === 'object' && !Array.isArray(v) ? (v as T) : null);
const str = (v: unknown): string | null => (typeof v === 'string' && v ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);

export const eligibilityMapOf = (row: Row): GateEligibility | null => obj<GateEligibility>(field(row, 'eligibility'));
export const normalModeDetailRawOf = (row: Row): NormalModeDetailRaw | null =>
  obj<NormalModeDetailRaw>(field(row, 'normalModeDetail', 'normal_mode_detail'));
export const statBasisOf = (row: Row): string | null => str(field(row, 'statBasis', 'stat_basis'));
export const opTravelMeaningOf = (row: Row): string | null => str(field(row, 'opTravelMeaning', 'op_travel_meaning'));
export const healthLanesOf = (row: Row): CpmHealthLanes | null => obj<CpmHealthLanes>(field(row, 'healthLanes', 'health_lanes'));

/** observed_time_s: a numeric payload field, so it rides `metrics`; also read at the top level. */
export function observedTimeOf(row: Row): number | null {
  const metrics = obj<Record<string, unknown>>(field(row, 'metrics'));
  return num(metrics?.observed_time_s) ?? num(field(row, 'observedTimeS', 'observed_time_s'));
}

/** The excluded PV spans of a window (health_lanes.pv_mask.excluded; also accepts a `window.pv_mask`), sorted by start. */
export function pvMaskSpansOf(row: Row): HealthMaskSpan[] {
  const lanes = healthLanesOf(row);
  const mask = obj<{ excluded?: unknown }>(lanes?.pv_mask) ?? obj<{ excluded?: unknown }>(obj<Record<string, unknown>>((lanes as Record<string, unknown> | null)?.window)?.pv_mask);
  const list = Array.isArray(mask?.excluded) ? (mask!.excluded as unknown[]) : [];
  return list
    .flatMap(x => {
      const s = obj<HealthMaskSpan>(x);
      return s && num(s.from_ms) != null && num(s.to_ms) != null && s.to_ms > s.from_ms ? [s] : [];
    })
    .sort((a, b) => a.from_ms - b.from_ms);
}

/** The window's simulation coverage (NOT_VERIFIED while the DCS bit is missing); null when the row has no health lanes. */
export const simulationCoverageOf = (row: Row): string | null => str(healthLanesOf(row)?.simulation_coverage);

/** A signal's lane (the engine keys a primary lane by its signal role, others "<role>#<kind>#<device>"); null when absent. */
export function laneOf(lanes: CpmHealthLanes | null | undefined, signal: string): HealthLaneShare | null {
  const all = lanes?.lanes;
  if (!all || typeof all !== 'object') return null;
  const key = signal.toUpperCase();
  return obj<HealthLaneShare>(all[key]) ?? obj<HealthLaneShare>(Object.entries(all).find(([k]) => k.toUpperCase().startsWith(`${key}#`))?.[1]);
}
