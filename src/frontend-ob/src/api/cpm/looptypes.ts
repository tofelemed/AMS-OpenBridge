/**
 * CHG-330 (loop types Phase 6B round 1): what the loop pages read about a loop's structure beyond the Phase 6A clients
 * (./structures, ./instruments):
 * - the engine's `cascade` object (Phase 2, CHG-264..270) served on the gate matrix (full) and the window summary (compact) of
 *   a confirmed cascade member only; absent / null on every other loop;
 * - the cascade's model-based speed ratio records (Phase 3, CHG-293: GET /structures/{id}/response);
 * - the read-only role defaults (CHG-272: GET /structures/role-defaults);
 * - the instrument-health watch-only switch and the "what health would change" records (H2, CHG-304).
 * Reading needs analytics.view; the switch needs an Admin or SuperAdmin (403 with a plain sentence otherwise).
 */
import { apiJson } from '../apiFetch';
import { CPM_BASE } from './base';

export type CascadeState =
  | 'CLOSED' | 'MASTER_MANUAL' | 'MASTER_NOT_CONTROLLING' | 'OPEN' | 'OPEN_SLAVE_MANUAL' | 'PRIMARY_DIRECT'
  | 'SLAVE_NOT_CONTROLLING' | 'UNKNOWN'
  /** CHG-430 (R02 H5, CHG-391): slave in RCAS - its set point comes from a supervisory computer, no closed-pair claim. */
  | 'SUPERVISORY_SP';

export type PairCause =
  | 'INSTRUMENT' | 'CASCADE_NOT_CLOSED' | 'SLAVE_VALVE' | 'SLAVE_CYCLES' | 'SLAVE_LIMITED_OR_NOT_FOLLOWING'
  | 'TOO_CLOSE_IN_SPEED' | 'MASTER_TUNING_OR_DISTURBANCE' | 'NOT_DECIDED' | 'NO_PAIR_PROBLEM';

/** The compact copy on the window summary (cplm-api GateMatrixCascade.Compact). */
export interface CpmCascadeCompact {
  structure_id?: string | null;
  role?: string | null;
  partner_loop_id?: string | null;
  master_loop_id?: string | null;
  slave_loop_id?: string | null;
  dominant_state?: CascadeState | string | null;
  closed_share?: number | null;
  problem_exists?: boolean | null;
  cause?: PairCause | string | null;
  cause_loop_id?: string | null;
  affected_loop_id?: string | null;
  counted_on_loop_id?: string | null;
  own_exclusion?: string | null;
}

/** The full object as the engine stored it (Flink structure/PairAssessment.write); NaN measures arrive as null. */
export interface CpmCascade extends CpmCascadeCompact {
  method_id?: string;
  samples?: number;
  state_shares?: Partial<Record<CascadeState, number>>;
  unexpected_master_mode_share?: number | null;
  sp_quiet_share?: number | null;
  /** CHG-430: UNEXPLAINED_DEMAND_MISMATCH replaces CHECK_LINK_OR_SCALING after R02 (L2, CHG-398); both are a bad link. */
  link_state?: 'OK' | 'CHECK_LINK_OR_SCALING' | 'UNEXPLAINED_DEMAND_MISMATCH' | 'NOT_RESOLVABLE' | string;
  link_mismatch_share?: number | null;
  follow_state?: 'FOLLOWS' | 'NOT_FOLLOWING' | 'NOT_RESOLVABLE' | string;
  follow_outside_share?: number | null;
  follow_lag_s?: number | null;
  speed_ratio_state?: 'GOOD' | 'ACCEPTABLE' | 'POOR' | 'NOT_RESOLVABLE' | string;
  speed_ratio?: number | null;
  /** INTEGRAL_TIME (the Phase 2 proxy) or MODEL (Phase 3). */
  speed_ratio_basis?: string | null;
  speed_ratio_model_state?: string | null;
  speed_ratio_model_reason?: string | null;
  slave_limited?: boolean;
  slave_limited_share?: number | null;
  master_period_s?: number | null;
  slave_period_s?: number | null;
  slave_cycles_alone?: 'TRUE' | 'FALSE' | 'NOT_RESOLVABLE' | string;
  who_leads?: 'MASTER' | 'SLAVE' | 'NOT_DECIDED' | string;
  who_leads_lag_s?: number | null;
  /** CHG-430: R02 adds VP_BRANCH_UNCONFIRMED (H3) and FEEDBACK_FAULT (H2). */
  slave_vp_state?: 'VP_FOLLOWS' | 'VP_NOT_FOLLOWING' | 'NO_VP' | 'VP_BRANCH_UNCONFIRMED' | 'FEEDBACK_FAULT' | string;
  slave_vp_mismatch_share?: number | null;
  /** CHG-430: after R02 (H6) SHAPE_FOUND is a description only; STICTION_QUALIFIED is the multi-evidence result. */
  slave_shape_state?: 'SHAPE_FOUND' | 'STICTION_QUALIFIED' | 'NO_SHAPE' | 'NOT_EVALUATED' | string;
  master_bad_share?: number | null;
  slave_bad_share?: number | null;
  cause_reason?: string | null;
  own_judged_share?: number | null;
  own_masked_samples?: number | null;
  own_masked_good_error_pct?: number | null;
  own_masked_mae?: number | null;
  own_diagnosis?: string | null;
  /** CHG-376 (Phase 4 CHG-348): runs of one state over the window (at most 288); absent on results before Phase 4. */
  state_segments?: CascadeStateRun[] | null;
  state_segments_truncated?: boolean | null;
  // ── CHG-430 (R02 workstream A, CHG-390..398): written only when the engine has them; a pre-R02 record has none ──
  /** H5: raw modes with no exact vocabulary word (the state read UNKNOWN, reason MODE_NOT_IN_VOCABULARY). */
  unmapped_modes?: string[] | null;
  /** M1: IDENTIFIED_MODEL / TI_PROXY / UNAVAILABLE; CONFIRMING / PROVISIONAL / NONE; VALIDATED / CANDIDATE / UNKNOWN. */
  speed_estimation_method?: string | null;
  speed_evidence_authority?: string | null;
  speed_model_quality?: string | null;
  speed_threshold_policy?: string | null;
  /** MASTER_TI_MISSING_OR_ZERO, SLAVE_TI_DISABLED, ..._TI_UNIT_AMBIGUOUS, NO_ELIGIBLE_TIME: never a fault. */
  speed_unavailable_reason?: string | null;
  /** M2: SERVICE_ERROR or MODEL_RESIDUAL. */
  follow_basis?: string | null;
  follow_model_residual_share?: number | null;
  /** H1 / M3: candidate explanations with their evidence, what was seen, which checks a bad signal stopped. */
  hypotheses?: CascadeHypothesis[] | null;
  observations?: string[] | null;
  unresolved?: boolean | null;
  inhibited_checks?: string[] | null;
  instrument_loop_ids?: string[] | null;
  independent_cause?: string | null;
  independent_cause_loop_id?: string | null;
  independent_cause_reason?: string | null;
  /** H9: the pair dynamics read only eligible, homogeneous time. */
  eligible_duration_s?: number | null;
  eligible_segments?: number | null;
  dynamics_segment_s?: number | null;
  /** STATE_<state>, SLAVE_INPUT_INVALID, MASTER_INPUT_INVALID, DATA_GAP -> seconds. */
  excluded_durations_s?: Record<string, number> | null;
}

/** CHG-430 (R02 M3, Flink structure/PairHypothesis): one candidate explanation of a pair problem. */
export interface CascadeHypothesis {
  /** SLAVE_VALVE, SLAVE_CYCLES, SUPPLY_OR_CAPACITY, UPSTREAM_DEMAND, SLAVE_TUNING, TOO_CLOSE_IN_SPEED, MASTER_TUNING, SHARED_DISTURBANCE. */
  cause: string;
  loop_id?: string | null;
  status?: 'SUPPORTED' | 'CANDIDATE' | string | null;
  supporting?: string[] | null;
  contradicting?: string[] | null;
}

/** CHG-376: one run of a cascade state inside a window (epoch ms). */
export interface CascadeStateRun { from_ms: number; to_ms: number; state: CascadeState | string }

/** The `cascade` object on a cascade member's System Response event (Flink response/cascade/CascadeStamp). */
export interface CpmResponseCascade {
  method_id?: string;
  structure_id?: string | null;
  role?: string | null;
  partner_loop_id?: string | null;
  /** INNER (slave) / OUTER (master). */
  model?: 'INNER' | 'OUTER' | string | null;
  input?: 'MASTER_OP_AS_SLAVE_SP' | 'OWN_OUTPUT' | string | null;
  reference?: 'REMOTE' | 'LOCAL' | string | null;
  own_mode_at_start?: string | null;
  partner_mode_at_start?: string | null;
  state_at_start?: CascadeState | string | null;
  own_mode_at_end?: string | null;
  partner_mode_at_end?: string | null;
  state_at_end?: CascadeState | string | null;
  samples?: number | null;
  closed_share?: number | null;
}

// ── cascade speed ratio from the models (Phase 3) ─────────────────────────────

export interface PairModel {
  loopId?: string | null;
  eventId?: string | null;
  methodRunId?: string | null;
  modelState?: string | null;
  family?: string | null;
  deadTimeS?: number | null;
  timeConstantS?: number | null;
  effectiveTimeS?: number | null;
  /** DEAD_TIME_PLUS_LAGS / CLOSED_LOOP_T63 / INTEGRATING_WITHOUT_T63. */
  effectiveTimeBasis?: string | null;
  sampleGridS?: number | null;
  t0Ms?: number | null;
  tEndMs?: number | null;
}

export interface PairResponseRecord {
  pairRecordId: string | null;
  structureId: string | null;
  masterLoopId: string | null;
  slaveLoopId: string | null;
  speedRatio: number | null;
  speedRatioState: 'GOOD' | 'ACCEPTABLE' | 'POOR' | 'NOT_RESOLVABLE' | string | null;
  /** INNER_MODEL_MISSING / OUTER_MODEL_MISSING / SAMPLES_TOO_SLOW when not resolvable. */
  speedRatioReason: string | null;
  speedRatioBasis: string | null;
  ratioLowerBound: number | null;
  inner: PairModel | null;
  outer: PairModel | null;
  thresholds: { good?: number; preferred?: number; poorMax?: number } | null;
  computedAtMs: number | null;
  purpose: string | null;
}

export interface CascadeResponse { structureId: string; latest: PairResponseRecord | null; history: PairResponseRecord[] }

export const getCascadeResponse = (structureId: string, limit = 20) =>
  apiJson<CascadeResponse>(`${CPM_BASE}/structures/${encodeURIComponent(structureId)}/response?limit=${limit}`);

// ── role defaults (read-only contract) ───────────────────────────────────────

export interface RoleDefaultValue { value: number; unit?: string; meaning?: string }
export interface RoleDefaultsRole { normal_mode_default?: string; engine_phase?: number; checks?: Record<string, string>; note?: string }
export interface RoleDefaults {
  contract: string;
  version: number;
  description?: string;
  pair?: Record<string, RoleDefaultValue>;
  checks?: Record<string, unknown>;
  rules?: unknown;
  roles: Record<string, RoleDefaultsRole>;
}

export const getRoleDefaults = () => apiJson<RoleDefaults>(`${CPM_BASE}/structures/role-defaults`);

// ── instrument health: the watch-only switch and its effects (H2) ────────────

export type HealthMode = 'WATCH' | 'ENFORCE';

export interface SiteModeView {
  mode: HealthMode; changedBy?: string | null; changedAt?: string | null; note?: string | null;
  linkedLoops: number; firstLinkAt?: string | null; watchDays?: number | null;
}
export interface UnitModeView {
  unit: string; override?: HealthMode | null; effective: HealthMode; since?: string | null;
  linkedLoops: number; firstLinkAt?: string | null; watchDays?: number | null;
}
export interface HealthModeOverview { site: SiteModeView; units: UnitModeView[]; default: HealthMode }

export interface HealthModeRequest {
  scope: 'SITE' | 'UNIT';
  unit?: string | null;
  /** null clears a unit's override (it follows the site again). */
  mode: HealthMode | null;
  note?: string | null;
  acknowledgeShortWatch?: boolean;
}
export interface HealthModeResult { scope: string; unit?: string | null; mode?: HealthMode | null; effective: HealthMode; changed: boolean; republished: number }

export interface HealthModeHistoryRow {
  id: number; scope: 'SITE' | 'UNIT' | string; unit?: string | null; modeFrom?: HealthMode | null; modeTo?: HealthMode | null;
  changedBy: string; changedAt: string; note?: string | null; acknowledgedShortWatch: boolean;
}

export type HealthEffect =
  | 'WINDOW_EXCLUDED' | 'POSITIONER_FAILED' | 'LIMITED' | 'LIMITED_BY_PARTNER' | 'NOT_CHECKED' | 'FUNCTION_CHECK'
  | 'MAINTENANCE' | 'NO_COMM' | 'SHORT_FAULT';

export interface HealthEffectItem {
  loopId: string; windowKind: string; windowStart: string; windowEnd: string; healthMode?: HealthMode | null; applied: boolean;
  /** What the effect changed (or would change): diagnosis, severity, family, confidence, G0..G15, cascade cause, flags. */
  changed: string[];
  effects: Array<HealthEffect | string>;
  withDiagnosis?: string | null;
  withoutDiagnosis?: string | null;
}
export interface HealthEffectPage {
  total: number; items: HealthEffectItem[];
  /** CHG-375: linkedLoops = loops of the same plant scope with a device link in force (absent on an older cplm-api). */
  summary: { windows: number; loops: number; byEffect: Record<string, number>; linkedLoops?: number };
}
/** CHG-375: site / area (plant scope) and effect are filtered on the server (an older cplm-api ignores them). */
export interface HealthEffectQuery {
  loopId?: string; unit?: string; site?: string; area?: string; effect?: string; from?: string; to?: string; applied?: boolean;
  limit?: number; offset?: number;
}

const put = (body: unknown): RequestInit => ({ method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body ?? {}) });
const IBASE = `${CPM_BASE}/instruments`;

export const getHealthMode = () => apiJson<HealthModeOverview>(`${IBASE}/health-mode`);
export const setHealthMode = (req: HealthModeRequest) => apiJson<HealthModeResult>(`${IBASE}/health-mode`, put(req));
export const getHealthModeHistory = (limit = 100) =>
  apiJson<{ count: number; history: HealthModeHistoryRow[] }>(`${IBASE}/health-mode/history?limit=${limit}`).then(r => r.history);

export function getHealthEffects(q: HealthEffectQuery = {}) {
  const p = new URLSearchParams();
  for (const [k, v] of Object.entries(q)) if (v !== undefined && v !== null && v !== '') p.set(k, String(v));
  return apiJson<HealthEffectPage>(`${IBASE}/health-effects${p.size ? `?${p}` : ''}`);
}

// ── a cascade member's window (Phase 4, CHG-349) ─────────────────────────────

/**
 * CHG-379 (loop types Phase 6B round 2a): GET loops/{loopId}/windows/cascade - the structure valid at the window end, the
 * partner's result of the same window and the state runs (Replay, Window Inspector). `reason` is NOT_A_CASCADE_MEMBER,
 * NO_WINDOW or NO_PAIR_RESULT when there is nothing to show; 404 (LOOP_NOT_FOUND) for an unregistered loop.
 */
export interface CascadeWindow {
  loopId: string;
  windowKind: string;
  windowStart?: string | null;
  windowEnd?: string | null;
  reason?: 'NOT_A_CASCADE_MEMBER' | 'NO_WINDOW' | 'NO_PAIR_RESULT' | string | null;
  role?: string | null;
  structure?: {
    structureId: string; kind: string; name?: string | null; status?: string | null; validFrom?: string | null; validTo?: string | null;
    members: Array<{ loopId: string; role: string; outputDrives?: string | null; displayName?: string | null }>;
  } | null;
  partner?: {
    loopId: string; displayName?: string | null; windowEnd?: string | null; diagnosis?: string | null; ownExclusion?: string | null;
    normalMode?: string | null; normalModePct?: number | null;
  } | null;
  cascade?: CpmCascade | null;
  stateSegments?: CascadeStateRun[] | null;
  stateSegmentsTruncated?: boolean | null;
  normalMode?: string | null;
  normalModePct?: number | null;
}

export const getCascadeWindow = (loopId: string, windowKind: string, windowEnd: string, signal?: AbortSignal) =>
  apiJson<CascadeWindow>(
    `${CPM_BASE}/loops/${encodeURIComponent(loopId)}/windows/cascade?windowKind=${encodeURIComponent(windowKind)}&windowEnd=${encodeURIComponent(windowEnd)}`,
    { signal },
  );

// ── pair episodes (Phase 4, CHG-343) ─────────────────────────────────────────

/** CHG-378: the `pair` block on a Loop Events row of a cascade pair problem (absent on every other episode). */
export interface EventPair {
  structureId: string;
  cause?: PairCause | string | null;
  causeLoopId?: string | null;
  affectedLoopIds?: string[] | null;
  partnerLoopId?: string | null;
  /** CAUSE: the episode is on this loop (the problem is counted here); AFFECTED: the list was filtered by an affected loop. */
  thisLoopRole?: 'CAUSE' | 'AFFECTED' | string | null;
}

// ── Phase 5 kinds: the engine's `structure` object (CHG-384, loop types Phase 6B round 2b) ─────────────────────────

/** One valve of a split range (Flink structure/SplitRangeRules). */
export interface CpmSplitValve {
  valve: 'A' | 'B' | string;
  /** OWN_VP (the controller's VP), VP_B (its valve-B signal) or MEMBER_LOOP (a VALVE_A / VALVE_B loop's PV). */
  position_source?: string | null;
  active_share?: number | null;
  mismatch_share?: number | null;
  saturated_share?: number | null;
  closed_by_other_side_share?: number | null;
  travel_pp?: number | null;
  /** NO_VP, NOT_RESOLVABLE, STUCK, VP_NOT_FOLLOWING, VP_FOLLOWS; R02: FEEDBACK_FAULT, UNAVAILABLE, NO_BRANCH_CONFIRMED. */
  state?: string | null;
  // CHG-431 (R02 workstream B, CHG-400 / 404): written only when known
  member_loop_id?: string | null;
  demanded_travel_pp?: number | null;
  feedback_invalid_share?: number | null;
  available?: boolean | null;
  /** VALID / INVALID / UNKNOWN (the positioner's health at fusion). */
  positioner_health?: string | null;
  feedback_fault?: string | null;
}

/**
 * The `structure` object the engine writes on a long / gate result of a RATIO / SPLIT_RANGE / OVERRIDE / FEEDFORWARD member
 * (method structure-type/v1, design loop-types-phase5-design.md 5.1; snake case; absent outside these structures). NaN
 * measures arrive as null. NOTE: a cplm-api gate read carries it only once it passes `structure` through (as it does `cascade`).
 */
export interface CpmStructureResult {
  method_id?: string;
  kind?: 'RATIO' | 'SPLIT_RANGE' | 'OVERRIDE' | 'FEEDFORWARD' | string;
  structure_id?: string | null;
  role?: string | null;
  partner_loop_ids?: string[] | null;
  samples?: number | null;
  /** OK, PARTIAL, MISSING, NOT_CONFIGURED; the rules act only on OK / PARTIAL. */
  signal_state?: 'OK' | 'PARTIAL' | 'MISSING' | 'NOT_CONFIGURED' | string | null;
  signal_share?: number | null;
  own_judged_share?: number | null;
  own_exclusion?: string | null;
  flags?: string[] | null;
  finding?: string | null;
  finding_valve?: 'A' | 'B' | string | null;
  /** WILD_FLOW_OR_RATIO_MISSING, SPLIT_POINTS_MISSING, FEEDFORWARD_SIGNAL_MISSING, SELECTED:<loop>, ... */
  reason?: string | null;
  // split range
  side_a_share?: number | null;
  side_b_share?: number | null;
  at_split_share?: number | null;
  crossings_per_hour?: number | null;
  dominant_side?: 'A' | 'B' | string | null;
  valves?: CpmSplitValve[] | null;
  // ratio
  wild_flow_source?: string | null;
  ratio_source?: string | null;
  ratio_setting?: number | null;
  low_wild_flow_limit?: number | null;
  low_wild_flow_share?: number | null;
  active_share?: number | null;
  ratio_error_median_pct?: number | null;
  ratio_error_outside_share?: number | null;
  ratio_error_state?: string | null;
  ratio_link_mismatch_share?: number | null;
  ratio_link_state?: string | null;
  follow_outside_share?: number | null;
  follow_state?: string | null;
  sp_quiet_share?: number | null;
  own_masked_samples?: number | null;
  own_masked_good_error_pct?: number | null;
  // override
  selected_share?: number | null;
  not_selected_share?: number | null;
  selected_unknown_share?: number | null;
  selector?: string | null;
  // feedforward
  ff_on_share?: number | null;
  ff_quiet_share?: number | null;
  ff_explained_share?: number | null;
  feedback_effort_factor?: number | null;
  // ── CHG-431 (R02 workstream B, CHG-403..409): written only when the engine has them ──
  /** INSUFFICIENT_STRUCTURE_CONTEXT when the member signals / settings did not arrive (M8); null otherwise. */
  context_status?: string | null;
  /** M8: every further structure the loop belongs to, each judged (primary first). */
  others?: CpmStructureResult[] | null;
  // ratio (M4)
  basis_state?: 'DECLARED' | 'NOT_DECLARED' | string | null;
  ratio_basis?: string | null;
  ratio_bias?: number | null;
  reverse_flow_share?: number | null;
  expected_sp_mean?: number | null;
  route_residual_mean?: number | null;
  tracking_error_mean?: number | null;
  achieved_ratio_median?: number | null;
  limit_active_share?: number | null;
  // split range (M10)
  overlap_share?: number | null;
  parent_travel_pp?: number | null;
  capacity_limited_share?: number | null;
  vp_branch?: string | null;
  // override (H7, L4)
  selector_switches?: number | null;
  switches_per_hour?: number | null;
  min_dwell_s?: number | null;
  mean_dwell_s?: number | null;
  actuator_owner_loop_id?: string | null;
  actuator_state?: string | null;
  actuator_residual_mean_pp?: number | null;
  unselected_pv_invalid_share?: number | null;
  // feedforward (M11)
  clipped_share?: number | null;
  op_travel_pp?: number | null;
  feedback_travel_pp?: number | null;
  ff_invalid_share?: number | null;
}

/** The `structure` stamp on a Phase 5 member's System Response event (Flink response/cascade/TypeStamp, structure-response/v1). */
export interface CpmResponseStructure {
  method_id?: string;
  structure_id?: string | null;
  kind?: string | null;
  role?: string | null;
  /** CONTROLLER_OUTPUT (split range with split points) or OWN_OUTPUT. */
  input?: string | null;
  own_mode_at_start?: string | null;
  own_mode_at_end?: string | null;
  samples?: number | null;
  /** ratio slave: INNER, REMOTE / LOCAL. */
  model?: string | null;
  reference?: string | null;
  /** split range: the event's side (A / B, null across the split), its own model key and the points used. */
  side?: 'A' | 'B' | string | null;
  holdout_key?: string | null;
  split_points?: { a_closed_at?: number; a_open_at?: number; b_closed_at?: number; b_open_at?: number; dead_band?: number } | null;
  /** override: the selector and the selected share of the event. */
  selector?: string | null;
  selected_share?: number | null;
  /** feedforward: whether the feedforward part moved more than the band during the event. */
  ff_band_pp?: number | null;
  ff_moved?: boolean | null;
  ff_range_pp?: number | null;
  /** SPLIT_POINTS_MISSING, SELECTED_SIGNAL_MISSING, FEEDFORWARD_SIGNAL_MISSING. */
  reason?: string | null;
}

// ── R02 results on the gate row (CHG-432 / CHG-433 / CHG-434): in looptypesR02.ts (file size), re-exported here ──
export * from './looptypesR02';
