/**
 * CHG-430 (loop types R02 screens, SME review R02 workstream A - CHG-390..398): the plain words for what the cascade pair engine
 * now writes beside its cause - the candidate explanations with their evidence (`hypotheses`), what it saw (`observations`), an
 * explicit "not decided" (`unresolved`), the speed ratio's method and authority, the eligible time the pair dynamics read, the
 * checks a bad signal stopped (`inhibited_checks`) and the partner's second, separate issue (`independent_cause`). Pure, so every
 * phrase is tested. Owner rules: no backend terms on screen, the detail goes in tooltips, an unresolved cause is never worded as
 * a firm one, an unavailable speed is never a fault. Unknown codes fall back to readable words (never blank).
 */
import type { CascadeHypothesis, CpmCascade } from '../../../api/cpm/looptypes';
import { cascadeStateWord, causeWords, secs } from './cascadeWords';

const lower = (code: string): string => code.toLowerCase().replace(/_/g, ' ');

/** A candidate explanation in words (lower case: it sits inside "possible causes: ..."). */
export const HYPOTHESIS_WORD: Record<string, string> = {
  SLAVE_VALVE: 'slave valve',
  SLAVE_CYCLES: 'slave cycles on its own',
  SUPPLY_OR_CAPACITY: 'supply or capacity',
  UPSTREAM_DEMAND: 'demand from the master',
  SLAVE_TUNING: 'slave tuning',
  TOO_CLOSE_IN_SPEED: 'master and slave too close in speed',
  MASTER_TUNING: 'master tuning',
  SHARED_DISTURBANCE: 'a shared disturbance',
};
export const hypothesisWord = (cause: string): string => HYPOTHESIS_WORD[cause] ?? lower(cause);

/** The evidence codes for and against a hypothesis. */
export const EVIDENCE_WORD: Record<string, string> = {
  VP_NOT_FOLLOWING: 'valve position does not follow',
  STICTION_QUALIFIED_SHAPE: 'sticking confirmed by several checks',
  VALVE_SHAPE_ONLY: 'valve shape only',
  SLAVE_CYCLES_ON_QUIET_SP: 'slave cycles with a steady set point',
  SPEED_RATIO_POOR: 'speed ratio too close',
  PROVISIONAL_SPEED_EVIDENCE: 'speed estimated from the integral times only',
  IDENTIFIED_MODEL: 'speed from the response models',
  TI_PROXY: 'speed estimated from the integral times',
  SLAVE_NOT_FOLLOWING: 'slave not following',
  SLAVE_AT_LIMIT: 'slave at a limit',
  NO_VALID_VP: 'no usable valve position',
  NO_STICTION_MULTI_EVIDENCE: 'sticking not confirmed',
  MASTER_SWING_DRIVES_SLAVE_TO_LIMIT: 'master swings drive the slave to a limit',
  WHO_LEADS: 'which loop moves first',
  SAME_PERIOD: 'both loops cycle at the same period',
};
export const evidenceWord = (code: string): string => EVIDENCE_WORD[code] ?? lower(code);

/** What the engine saw (observations): facts, not causes. */
export const OBSERVATION_WORD: Record<string, string> = {
  SLAVE_NOT_FOLLOWING: 'Slave not following',
  SLAVE_AT_LIMIT: 'Slave at a limit',
  VALVE_SUSPECTED: 'Valve shape seen',
  UPSTREAM_DEMAND_NOT_VALID: 'Master measurement not usable: the demand the slave follows is not valid',
  SLAVE_CYCLES_ON_QUIET_SP: 'Slave cycles with a steady set point',
};
export const observationWord = (code: string): string => OBSERVATION_WORD[code] ?? (lower(code).charAt(0).toUpperCase() + lower(code).slice(1));

/** The candidates the engine kept open (CANDIDATE first, then SUPPORTED), each once. */
function candidatesOf(hs: readonly CascadeHypothesis[] | null | undefined): string[] {
  const order = (h: CascadeHypothesis) => (h.status === 'SUPPORTED' ? 1 : 0);
  const out: string[] = [];
  for (const h of [...(hs ?? [])].sort((a, b) => order(a) - order(b))) {
    const w = hypothesisWord(h.cause);
    if (!out.includes(w)) out.push(w);
  }
  return out;
}

/** True when the engine did not decide the cause (R02 M3): `unresolved`, NOT_DECIDED, or the at-a-limit observation (M2). */
export function isUnresolved(c: Pick<CpmCascade, 'cause' | 'unresolved'> | null | undefined): boolean {
  if (!c) return false;
  return c.unresolved === true || c.cause === 'NOT_DECIDED' || c.cause === 'SLAVE_LIMITED_OR_NOT_FOLLOWING';
}

/**
 * The cause in words, never firmer than the engine: an unresolved cause reads "Not decided — possible causes: ..." from the
 * candidates in `hypotheses`; without them (a compact copy, a record before R02) the code's own words, which already say
 * "not decided" for the at-a-limit observation.
 */
export function pairCauseText(c: Pick<CpmCascade, 'cause' | 'unresolved' | 'hypotheses' | 'cause_loop_id'> | null | undefined): string | null {
  if (!c?.cause || c.cause === 'NO_PAIR_PROBLEM') return null;
  if (isUnresolved(c)) {
    const candidates = candidatesOf(c.hypotheses);
    if (candidates.length) return `Not decided — possible causes: ${candidates.join(', ')}`;
  }
  return causeWords(c.cause);
}

/** One tooltip line per hypothesis: "Slave valve (candidate): valve shape only; against: no usable valve position". */
export function hypothesisLines(hs: readonly CascadeHypothesis[] | null | undefined): string[] {
  return (hs ?? []).map(h => {
    const w = hypothesisWord(h.cause);
    const head = `${w.charAt(0).toUpperCase()}${w.slice(1)}${h.loop_id ? ` on ${h.loop_id}` : ''} (${h.status === 'SUPPORTED' ? 'supported' : 'possible'})`;
    const pro = (h.supporting ?? []).map(evidenceWord);
    const con = (h.contradicting ?? []).map(evidenceWord);
    return [head, pro.length ? `: ${pro.join(', ')}` : '', con.length ? `; against: ${con.join(', ')}` : ''].join('');
  });
}

/** The tooltip of a pair cause: the engine's reason, what was seen, and each candidate with its evidence. */
export function pairCauseTip(c: CpmCascade | null | undefined, reason?: string | null): string | null {
  if (!c) return reason ?? null;
  const seen = (c.observations ?? []).map(observationWord);
  const parts = [
    reason || null,
    seen.length ? `Seen: ${seen.join('; ')}.` : null,
    ...hypothesisLines(c.hypotheses).map(l => `${l}.`),
  ].filter((p): p is string => !!p);
  return parts.length ? parts.join(' ') : null;
}

/** The partner's second, separate issue (R02 H1): "Also: slave valve on LT_FIC10102"; null when none. */
export function independentIssueText(c: Pick<CpmCascade, 'independent_cause' | 'independent_cause_loop_id'> | null | undefined): string | null {
  if (!c?.independent_cause) return null;
  const w = causeWords(c.independent_cause);
  return `Also: ${w.charAt(0).toLowerCase()}${w.slice(1)}${c.independent_cause_loop_id ? ` on ${c.independent_cause_loop_id}` : ''}`;
}

// ── the speed ratio's method (R02 M1) ────────────────────────────────────────

export const SPEED_METHOD_WORD: Record<string, string> = {
  IDENTIFIED_MODEL: 'From the response models',
  TI_PROXY: 'Estimated from the integral times',
  UNAVAILABLE: 'Unavailable',
};
export const SPEED_AUTHORITY_WORD: Record<string, string> = {
  CONFIRMING: 'Can confirm a cause.',
  PROVISIONAL: 'An indication only: it cannot confirm a cause.',
  NONE: 'Not used as evidence.',
};
export const SPEED_MODEL_QUALITY_WORD: Record<string, string> = {
  VALIDATED: 'Both models are validated.',
  CANDIDATE: 'A model is still a candidate.',
  UNKNOWN: 'The model state is not known.',
};

/** Why no speed ratio could be made: "Master: integral time missing or zero". Never a fault. */
export function speedUnavailableWord(reason: string | null | undefined): string | null {
  if (!reason) return null;
  const m = /^(MASTER|SLAVE)_(.+)$/.exec(reason);
  const who = m ? (m[1] === 'MASTER' ? 'Master' : 'Slave') : null;
  const code = m ? m[2] : reason;
  const what = ({
    TI_MISSING_OR_ZERO: 'integral time missing or zero',
    TI_DISABLED: 'integral action switched off',
    TI_UNIT_AMBIGUOUS: 'integral time unit unclear',
    NO_ELIGIBLE_TIME: 'no usable time in the window',
  } as Record<string, string>)[code] ?? lower(code);
  return who ? `${who}: ${what}` : `${what.charAt(0).toUpperCase()}${what.slice(1)}`;
}

/** The speed evidence for a tooltip: method, authority, model quality; null on a record before R02. */
export function speedEvidenceTip(c: Pick<CpmCascade, 'speed_estimation_method' | 'speed_evidence_authority' | 'speed_model_quality' | 'speed_unavailable_reason'>): string | null {
  if (!c.speed_estimation_method) return null;
  const method = SPEED_METHOD_WORD[c.speed_estimation_method] ?? lower(c.speed_estimation_method);
  return [
    `${method}${c.speed_estimation_method === 'UNAVAILABLE' && c.speed_unavailable_reason ? ` (${speedUnavailableWord(c.speed_unavailable_reason)})` : ''}.`,
    c.speed_evidence_authority ? SPEED_AUTHORITY_WORD[c.speed_evidence_authority] ?? null : null,
    c.speed_model_quality ? SPEED_MODEL_QUALITY_WORD[c.speed_model_quality] ?? null : null,
  ].filter(Boolean).join(' ');
}

// ── the time the pair dynamics read (R02 H9) ─────────────────────────────────

/** Why time was left out of the pair dynamics: a cascade state, a bad measurement, a gap. */
export function excludedReasonWord(reason: string): string {
  if (reason.startsWith('STATE_')) return cascadeStateWord(reason.slice('STATE_'.length));
  return ({
    SLAVE_INPUT_INVALID: 'Slave measurement not usable',
    MASTER_INPUT_INVALID: 'Master measurement not usable',
    DATA_GAP: 'Data gap',
  } as Record<string, string>)[reason] ?? lower(reason);
}

/** "3.2 h in 2 pieces" (eligible time and segments); null on a record before R02. */
export function eligibleTimeText(c: Pick<CpmCascade, 'eligible_duration_s' | 'eligible_segments'>): string | null {
  if (typeof c.eligible_duration_s !== 'number' || !Number.isFinite(c.eligible_duration_s)) return null;
  const n = c.eligible_segments;
  return `${secs(c.eligible_duration_s)}${typeof n === 'number' && n > 1 ? ` in ${n} pieces` : ''}`;
}

/** The left-out time by reason, largest first: [{label, value}] (only reasons with time). */
export function excludedTimeRows(c: Pick<CpmCascade, 'excluded_durations_s'>): Array<{ label: string; value: string }> {
  return Object.entries(c.excluded_durations_s ?? {})
    .filter((e): e is [string, number] => typeof e[1] === 'number' && Number.isFinite(e[1]) && e[1] > 0)
    .sort((a, b) => b[1] - a[1])
    .map(([r, v]) => ({ label: `Left out: ${excludedReasonWord(r).charAt(0).toLowerCase()}${excludedReasonWord(r).slice(1)}`, value: secs(v) }));
}

// ── checks a bad signal stopped (R02 H1) ─────────────────────────────────────

/** The engine's check codes in `inhibited_checks` -> the pair measure they belong to. */
export const INHIBITED_MEASURE: Record<string, string> = {
  SLAVE_CYCLE: 'pair-cycles', SLAVE_CYCLES_ALONE: 'pair-cycles', MASTER_CYCLE: 'pair-cycles', SAME_PERIOD: 'pair-cycles',
  SLAVE_FOLLOW: 'pair-follow', SLAVE_LIMIT: 'pair-limit', SLAVE_SHAPE: 'pair-shape', WHO_LEADS: 'pair-leads',
  SLAVE_VP: 'pair-valve', MASTER_SWING: 'pair-limit',
};
export const INHIBITED_WORD = 'Not checked: measurement not usable';
export const INHIBITED_HELP = 'An instrument this check uses was not usable in the window, so only this check was stopped.';

/** True when a bad signal stopped this pair measure in the window. */
export const isInhibited = (c: Pick<CpmCascade, 'inhibited_checks'>, measureId: string): boolean =>
  (c.inhibited_checks ?? []).some(k => INHIBITED_MEASURE[k] === measureId);
