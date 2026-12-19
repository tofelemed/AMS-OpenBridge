/**
 * CHG-432 / CHG-433 / CHG-434 (loop types R02 screens): the plain words for what the engine writes after SME review R02 outside
 * the cascade pair (that is cascadeEvidenceWords): instrument health (CHG-410..414: "not usable", the response censor reasons,
 * the excluded PV spans, every active device condition worst first, the exact PRM text), the per-gate eligibility and "not
 * supported yet" (CHG-423, #42), the normal-mode detail (CHG-420), the time-weighted statistics (CHG-424), a cascade master's
 * slave demand movement (CHG-426), the new episode close reasons and the linked loop (CHG-422), and the R02 notes (flags).
 * Pure, so every phrase is tested; no import of vocabulary.ts (it imports this file's words through codeLabel).
 */
import type { GateEligibility, HealthMaskSpan, KpiNormalModeDetail, NormalModeDetailRaw } from '../../../api/cpm/looptypes';
import { pct, secs } from './cascadeWords';

const lower = (code: string): string => code.toLowerCase().replace(/_/g, ' ');
const sentence = (t: string): string => (t ? `${t.charAt(0).toUpperCase()}${t.slice(1)}` : t);

// ── per-gate eligibility (CHG-433, R02 M9) ───────────────────────────────────

export const NOT_SUPPORTED_WORD = 'Not supported yet';

/** What a not-evaluated check's status means. */
export const ELIGIBILITY_WORD: Record<string, string> = {
  NOT_APPLICABLE: 'Not applicable',
  INVALID_INPUT: 'Input not usable',
  INSUFFICIENT_DATA: 'Not enough data',
  UNKNOWN_CONTEXT: 'Context not known',
  INSUFFICIENT_EXCITATION: 'Not enough movement',
  NOT_SUPPORTED: NOT_SUPPORTED_WORD,
};

/** The reasons the engine gives beside a status (unknown reasons read as words). */
const ELIGIBILITY_REASON: Record<string, string> = {
  NO_DATA: 'no data',
  NO_VP: 'no valve position mapped',
  NO_STEP_TEST: 'no approved step test',
  LONG_METRICS_NOT_QUALIFIED: 'the long-window figures did not qualify',
  NOT_EVALUATED: 'the check did not run',
  NOT_APPLICABLE: 'the check does not apply',
  INSUFFICIENT_DATA: 'too few samples',
  INSTRUMENT_HEALTH: 'an instrument was not usable',
  SENSOR: 'the transmitter was not usable',
  DATA_QUALITY: 'the data failed qualification',
  MODE: 'the loop was not in automatic',
  OPERATING_REGION: 'outside the operating region',
  COUNTED_ON_PARTNER: 'counted on the partner loop',
  NOT_SELECTED: 'not selected by the selector',
  WAITING_FOR_SLAVE: 'waiting for the slave',
  STRUCTURE_MISSING: 'the structure’s signals did not arrive',
  STRUCTURE_NOT_CONFIGURED: 'the structure’s signals are not set up',
  BANDWIDTH: 'limited by the sampling rate',
  G0_FAIL: 'the window failed data qualification',
};
export const eligibilityReasonWord = (reason: string | null | undefined): string | null =>
  reason ? ELIGIBILITY_REASON[reason] ?? lower(reason) : null;

/** "Not enough data: no valve position mapped" - the tooltip of a check or metric that was not calculated. */
export function eligibilityText(e: { status: string; reason?: string | null } | null | undefined): string | null {
  if (!e) return null;
  const word = ELIGIBILITY_WORD[e.status] ?? sentence(lower(e.status));
  const why = e.status === e.reason ? null : eligibilityReasonWord(e.reason);
  return why ? `${word}: ${why}` : word;
}

/** A gate's eligibility entry from a row's map, any key casing; null when the gate was evaluated (absent). */
export function eligibilityOf(map: GateEligibility | null | undefined, gate: string): { status: string; reason?: string | null } | null {
  if (!map || typeof map !== 'object') return null;
  const hit = map[gate] ?? Object.entries(map).find(([k]) => k.toUpperCase() === gate.toUpperCase())?.[1];
  return hit && typeof hit === 'object' && typeof hit.status === 'string' ? hit : null;
}

/** True for any NOT_SUPPORTED code (a loop class or measurement kind not built in this release, #42). */
export const isNotSupported = (code: string | null | undefined): boolean => !!code && /NOT_SUPPORTED(?!_BY_RECALCULATION)/.test(code.toUpperCase());

// ── normal-mode detail (CHG-433, R02 M5) ─────────────────────────────────────

/** One shape for the snake-case gate row copy and the camel-case KPI row copy. */
export function normalModeDetailOf(d: NormalModeDetailRaw | KpiNormalModeDetail | null | undefined): KpiNormalModeDetail | null {
  if (!d || typeof d !== 'object') return null;
  const r = d as NormalModeDetailRaw & KpiNormalModeDetail;
  return {
    basis: r.basis ?? null,
    knownPct: r.knownPct ?? r.known_pct ?? null,
    unknownPct: r.unknownPct ?? r.unknown_pct ?? null,
    residence: r.residence ?? null,
    requiredDuty: r.requiredDuty ?? r.required_duty ?? null,
    requiredPct: r.requiredPct ?? r.required_pct ?? null,
    requiredUnknownPct: r.requiredUnknownPct ?? r.required_unknown_pct ?? null,
  };
}

const MODE_WORD: Record<string, string> = { UNKNOWN: 'unknown' };
const has = (v: number | null | undefined): v is number => typeof v === 'number' && Number.isFinite(v);

/**
 * The tooltip of the normal-mode KPI: required (when a duty is declared), known and unknown time, and the time per mode.
 * Shares that are unavailable are said so, never 0 or 100 %. `basisNote: false` leaves the time-weighted note out (the caller
 * says it once with the observed time).
 */
export function normalModeDetailTip(raw: NormalModeDetailRaw | KpiNormalModeDetail | null | undefined, opts: { basisNote?: boolean } = {}): string | null {
  const d = normalModeDetailOf(raw);
  if (!d) return null;
  const parts: string[] = [];
  if (d.requiredDuty) {
    parts.push(has(d.requiredPct) ? `Normal mode ${pct(d.requiredPct)} of the required time with a known mode.`
      : 'No required time with a known mode, so no verdict.');
    if (has(d.requiredUnknownPct) && d.requiredUnknownPct > 0) parts.push(`Mode unknown for ${pct(d.requiredUnknownPct)} of the required time.`);
  } else {
    parts.push('No required duty is set for this loop, so there is no verdict.');
  }
  if (has(d.knownPct)) parts.push(`Normal mode ${pct(d.knownPct)} of the time with a known mode.`);
  if (has(d.unknownPct) && d.unknownPct > 0) parts.push(`Mode unknown for ${pct(d.unknownPct)} of the window.`);
  const res = Object.entries(d.residence ?? {})
    .filter((e): e is [string, number] => has(e[1]) && e[1] >= 0.005)
    .sort((a, b) => b[1] - a[1])
    .map(([m, v]) => `${MODE_WORD[m] ?? m} ${pct(v)}`);
  if (res.length) parts.push(`Time per mode: ${res.join(', ')}.`);
  if (d.basis === 'TIME' && opts.basisNote !== false) parts.push(TIME_BASIS_NOTE);
  return parts.join(' ');
}

// ── time-weighted statistics (CHG-433, R02 M12) ──────────────────────────────

export const TIME_BASIS_NOTE = 'Weighted by time: the values arrive irregularly, so each holds until the next one.';

/** The note for a figure computed on irregular updates; null for periodic data (the usual case, unchanged). */
export function statBasisNote(basis: string | null | undefined, observedTimeS?: number | null): string | null {
  if ((basis ?? '').toUpperCase() !== 'TIME') return null;
  return has(observedTimeS) ? `${TIME_BASIS_NOTE} Observed ${secs(observedTimeS)}.` : TIME_BASIS_NOTE;
}

// ── a cascade master's output travel (CHG-433, R02 L7) ───────────────────────

export const SLAVE_DEMAND_WORD = 'Slave demand movement';
export const SLAVE_DEMAND_HELP = 'This loop is a cascade master: its output is the slave’s set point, so this is the demand it sends, not valve movement.';
/** True when the row's output travel is the slave's demand (the engine says so, or the loop is a confirmed cascade master). */
export const isSlaveDemand = (opTravelMeaning: string | null | undefined, role?: string | null): boolean =>
  (opTravelMeaning ?? '').toUpperCase() === 'SLAVE_DEMAND_MOVEMENT' || (role ?? '').toUpperCase() === 'MASTER';

// ── instrument health (CHG-432, R02 workstream C) ────────────────────────────

/** A response event's health censor reason, "PV_FUNCTION_CHECK:LT_TT10101" -> "PV transmitter in function check (LT_TT10101)". */
export function healthCensorWord(code: string | null | undefined): string | null {
  const raw = (code ?? '').trim();
  const [head, device] = [raw.split(':')[0].toUpperCase(), raw.includes(':') ? raw.slice(raw.indexOf(':') + 1) : null];
  const word = ({
    PV_MEASUREMENT_INVALID: 'PV measurement not usable',
    PV_FUNCTION_CHECK: 'PV transmitter in function check',
    POSITIONER_INVALID: 'Positioner not usable',
    POSITIONER_FUNCTION_CHECK: 'Positioner in function check',
  } as Record<string, string>)[head];
  if (!word) return null;
  return device ? `${word} (${device})` : word;
}

/** A device condition (worst first in the engine's list) in words. */
export const CONDITION_WORD: Record<string, string> = {
  INVALID: 'Not usable',
  MEASUREMENT_INVALID: 'Measurement not usable',
  F_AFFECTS_SIGNAL: 'Failure on this signal',
  FUNCTION_CHECK: 'Function check',
  C_TEST_ACTIVE: 'Function check (test active)',
  MEASUREMENT_DEGRADED: 'Measurement degraded',
  S_DEGRADED: 'Out of specification',
  DEGRADED: 'Degraded',
  M_CONTEXT_ONLY: 'Maintenance request (advice only)',
  M_WITH_DEGRADED_MEASUREMENT: 'Maintenance request, measurement degraded',
  MAINTENANCE: 'Maintenance request',
  NO_COMM: 'No comm',
  NOT_CHECKED: 'Not checked',
  STATE_INCOMPLETE: 'State not complete',
  IMPACT_UNKNOWN: 'Effect on the signal not known',
  FLAG_ON_INDEPENDENT_VARIABLE: 'Condition on another function of the device',
  NO_ACTIVE_DIAGNOSTIC: 'No active condition',
};
export const conditionWord = (c: string): string => CONDITION_WORD[c.toUpperCase()] ?? sentence(lower(c));
/** Every active condition, worst first as the engine sends them, each once. */
export const conditionsText = (conds: readonly string[] | null | undefined): string | null => {
  const words = [...new Set((conds ?? []).map(conditionWord))];
  return words.length ? words.join(' · ') : null;
};

export const SIMULATION_NOT_VERIFIED = 'Simulation not verified: the control system does not send its simulation flag yet.';
export const CHANGE_ONLY_NOTE = 'The device reports only on a change, so an unchanged state is not stale.';

/** An excluded PV span as a band label: "PV not usable" / "PV in function check". */
export const maskSpanLabel = (s: Pick<HealthMaskSpan, 'condition'>): string =>
  (s.condition ?? '').toUpperCase() === 'FUNCTION_CHECK' ? 'PV in function check' : 'PV not usable';

/** The span's tooltip: device, the exact PRM text, every condition, and the simulation note when it applies. */
export function maskSpanDetail(s: HealthMaskSpan, simulationCoverage?: string | null): string {
  const parts = [
    'Left out of the calculations.',
    s.device_id ? `Device ${s.device_id}.` : null,
    ...(s.diagnostics ?? []).map(d => `${d}.`),
    conditionsText(s.conditions) ? `Conditions: ${conditionsText(s.conditions)}.` : null,
    (simulationCoverage ?? '').toUpperCase() === 'NOT_VERIFIED' ? SIMULATION_NOT_VERIFIED : null,
  ];
  return parts.filter(Boolean).join(' ');
}

// ── episodes (CHG-434, R02 M7) ───────────────────────────────────────────────

export const CLOSE_REASON_WORD: Record<string, string> = {
  DIAGNOSIS_CORRECTED: 'Diagnosis corrected',
  DEVICE_REPLACED: 'Device replaced',
  DEVICE_DECOMMISSIONED: 'Device taken out of service',
  DECOMMISSIONED: 'Device taken out of service',
};
export const CLOSE_REASON_HELP: Record<string, string> = {
  DIAGNOSIS_CORRECTED: 'A later check showed the finding did not apply (for example the check does not apply to the loop’s role). Not a recovery.',
  DEVICE_REPLACED: 'The device behind the finding was replaced. Not a recovery.',
  DEVICE_DECOMMISSIONED: 'The device behind the finding was taken out of service. Not a recovery.',
  DECOMMISSIONED: 'The device behind the finding was taken out of service. Not a recovery.',
};
/** A valve episode closes as recovered only when the valve moved in the window. */
export const VALVE_RECOVERED_HELP = 'Closed by a fault-free result in which the valve moved, so it showed it is free.';
export const linkedLoopText = (loop: string): string => `Linked to ${loop}`;
export const LINKED_HELP = 'The finding is now counted on the cascade partner. This episode stays open, linked to it.';

// ── R02 notes (flags) and statuses, for codeLabel ────────────────────────────

const R02_CODE_WORD: Record<string, string> = {
  PAIR_UPSTREAM_DEMAND_NOT_VALID: 'Master measurement not usable: the demand this loop follows is not valid',
  PAIR_INDEPENDENT_ISSUE: 'A second, separate issue in the pair',
  PAIR_PARTNER_INSTRUMENT: 'The partner loop’s instrument is not usable',
  POSITION_FEEDBACK_FAULT: 'Position feedback not usable — not a sticking valve',
  INVALID_INPUT: 'Input not usable',
  UNKNOWN_CONTEXT: 'Context not known',
  INSUFFICIENT_EXCITATION: 'Not enough movement',
  NOT_SUPPORTED: NOT_SUPPORTED_WORD,
  INSUFFICIENT_STRUCTURE_CONTEXT: 'Not enough data to judge this structure',
  SELECTION_UNKNOWN: 'Not checked: the selector’s choice is not known',
  ...CLOSE_REASON_WORD,
};
/** The words of an R02 code for the shared vocabulary (codeLabel); null for any other code. */
export const r02CodeWord = (code: string): string | null => R02_CODE_WORD[code] ?? (isNotSupported(code) ? NOT_SUPPORTED_WORD : null);
