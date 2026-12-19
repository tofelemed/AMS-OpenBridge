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
  | 'SLAVE_NOT_CONTROLLING' | 'UNKNOWN';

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
  link_state?: 'OK' | 'CHECK_LINK_OR_SCALING' | 'NOT_RESOLVABLE' | string;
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
  slave_vp_state?: 'VP_FOLLOWS' | 'VP_NOT_FOLLOWING' | 'NO_VP' | string;
  slave_vp_mismatch_share?: number | null;
  slave_shape_state?: 'SHAPE_FOUND' | 'NO_SHAPE' | 'NOT_EVALUATED' | string;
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
