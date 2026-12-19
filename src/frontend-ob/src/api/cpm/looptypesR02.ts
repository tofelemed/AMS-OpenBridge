/**
 * CHG-432 / CHG-433 / CHG-434 (loop types R02 screens): the R02 engine results a gate row, a KPI drill-down row and an episode
 * row may carry - per-gate eligibility, the normal-mode detail, the health lanes with the excluded PV spans, the linked loop.
 * Split from looptypes.ts (file size); looptypes.ts re-exports every type here, so importers use either file.
 */

/** CHG-433 (R02 M9, CHG-423): why a gate was not evaluated (absent = evaluated). NOT_SUPPORTED: a loop class not built yet (#42). */
export type GateEligibilityStatus =
  | 'NOT_APPLICABLE' | 'INVALID_INPUT' | 'INSUFFICIENT_DATA' | 'UNKNOWN_CONTEXT' | 'INSUFFICIENT_EXCITATION' | 'NOT_SUPPORTED' | string;
export type GateEligibility = Record<string, { status: GateEligibilityStatus; reason?: string | null }>;

/** CHG-433 (R02 M5, CHG-420): the engine's normal_mode_detail (snake case on the gate row). Shares 0..1; null = unavailable. */
export interface NormalModeDetailRaw {
  basis?: string | null;
  known_pct?: number | null;
  unknown_pct?: number | null;
  residence?: Record<string, number> | null;
  required_duty?: string | null;
  required_pct?: number | null;
  required_unknown_pct?: number | null;
}
/** The same as cplm-api serves it on a KPI drill-down row (KpiNormalModeDetail, camel case). */
export interface KpiNormalModeDetail {
  basis?: string | null;
  knownPct?: number | null;
  unknownPct?: number | null;
  residence?: Record<string, number> | null;
  requiredDuty?: string | null;
  requiredPct?: number | null;
  requiredUnknownPct?: number | null;
}

/** CHG-432 (R02 workstream C, CHG-410..414): one excluded PV span of a window (Flink health/HealthMask). */
export interface HealthMaskSpan {
  from_ms: number;
  to_ms: number;
  /** INVALID or FUNCTION_CHECK. */
  condition?: string | null;
  reason?: string | null;
  device_id?: string | null;
  conditions?: string[] | null;
  /** The exact PRM text, "code (category): text". */
  diagnostics?: string[] | null;
}
export interface HealthMask {
  lane?: string | null;
  start_ms?: number | null;
  end_ms?: number | null;
  known?: boolean | null;
  eligible_ms?: number | null;
  excluded_ms?: number | null;
  unknown_ms?: number | null;
  excluded?: HealthMaskSpan[] | null;
}
/** One signal lane's shares over the window (Flink health/LaneShare); conditions worst first. */
export interface HealthLaneShare {
  device_id?: string | null;
  fail_share?: number | null;
  function_check_share?: number | null;
  worst_reason?: string | null;
  conditions?: string[] | null;
  diagnostics?: string[] | null;
  freshness_basis?: string | null;
}
/** The gate row's `health_lanes` (Flink fusion/HealthLanes.toJson); R02 keys only when the loop has a linked lane. */
export interface CpmHealthLanes {
  configured?: boolean | null;
  pv_eligibility?: string | null;
  lanes?: Record<string, HealthLaneShare> | null;
  mandatory?: boolean | null;
  pv_mask?: HealthMask | null;
  /** NOT_VERIFIED while the DCS simulation bit is not available (D11). */
  simulation_coverage?: string | null;
}

/** CHG-434 (R02 M7, CHG-422): an open episode whose finding moved to the cascade partner names it (absent otherwise). */
export interface EventLinked { linkedLoopId?: string | null }
