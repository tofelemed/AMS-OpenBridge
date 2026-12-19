/**
 * 2026-09-17 audit F19/F20: the System Response page in words. One state per event row with a
 * one-line finding, the result card (model family from the kernel's method, parameters with ± and
 * units, validation verdict, one sentence on identifiability), the key results apart from the 52-row
 * catalogue, the subgates A–H as steps. Everything here re-shapes what the kernel reported.
 * CHG-337 (loop types): the censor reason CASCADE_NOT_CLOSED reads "Cascade opened".
 */
import type { ResponseEventDetail, ResponseEventSummary, ResponseQuantity, ResponseRetention, ResponseSubgate } from '../../../api/cpm/response';
import type { CpmTone } from '../shared';
import { fmt, metricOf, quantityText, stateTone, typographicUnit } from './responseSupport';
import { codeLabel, lowerFirst, phrase } from '../vocabulary';
import { cascadeCodeWord } from './cascade/cascadeResponseWords';
import { isNotSupported } from '../looptypes/r02Words';

export const humanise = (code: string | null | undefined): string => (code ?? '').trim() ? phrase(code) : '';
/** CHG-337: a censor reason in words, the cascade's own ("cascade opened") included. */
const censorWords = (code: string | null | undefined): string => {
  if (isNotSupported(code)) return 'loop not supported yet';   // CHG-399: LOOP_NOT_SUPPORTED:<reason> - no capture, no model
  const w = cascadeCodeWord(code);
  return w ? lowerFirst(w) : humanise(code);   // CHG-432: "PV measurement not usable" keeps its acronym
};
const sentence = (s: string) => (s ? s[0].toUpperCase() + s.slice(1) : s);

/** `finding` is the row's one line; `reason` is the same without the state it repeats (CHG-165, the Events table's column). */
export interface EventRowView { censored: boolean; state: string; tone: CpmTone; finding: string; reason: string }

/** One state per row: the model outcome when there is one, else what stopped the event. */
export function eventRowView(e: ResponseEventSummary): EventRowView {
  if (e.captureState === 'CENSORED') {
    const reason = sentence(censorWords(e.censorReason)) || 'No reason recorded';
    return { censored: true, state: 'CENSORED', tone: 'muted', finding: `Candidate censored · ${censorWords(e.censorReason) || 'no reason recorded'}`, reason };
  }
  if (e.eligibility === 'INELIGIBLE') {
    return { censored: false, state: 'INELIGIBLE', tone: 'bad', finding: `Ineligible · ${humanise(e.finding) || 'no reason recorded'}`, reason: sentence(humanise(e.finding)) || 'No reason recorded' };
  }
  if (e.captureState === 'REJECTED' || e.evaluationState === 'REJECTED') {
    const why = e.censorReason ? censorWords(e.censorReason) : humanise(e.finding);
    return { censored: false, state: 'REJECTED', tone: 'bad', finding: `Rejected · ${why || 'no reason recorded'}`, reason: sentence(why) || 'No reason recorded' };
  }
  const model = (e.modelState || 'NONE').toUpperCase();
  const finding = sentence(humanise(e.finding)) || 'No finding recorded';
  if (model !== 'NONE') return { censored: false, state: model, tone: stateTone(model), finding: `${finding} · model ${humanise(model)}`, reason: finding };
  const state = e.evaluationState || e.captureState;
  return { censored: false, state, tone: stateTone(state), finding, reason: finding };
}

/** The key results in catalogue order; the rest of the 52 live in the collapsed table. */
export const KEY_RESULT_IDS: Array<[string, string]> = [
  ['process_gain', 'Process gain K'], ['integrating_gain', 'Integrating gain'], ['dead_time', 'Dead time θ'], ['time_constant', 'Time constant τ'],
  ['time_constant_2', 'Second time constant τ₂'], ['damping_ratio', 'Damping ratio ζ'], ['natural_frequency', 'Natural frequency ωₙ'],
  ['t63', '63 % time'], ['rise_time_10_90', 'Rise time 10–90 %'], ['settle_response', 'Settling (response band)'], ['settle_target', 'Settling (target band)'],
  ['overshoot', 'Overshoot'], ['steady_error', 'Steady-state error'], ['iae', 'IAE'], ['ise', 'ISE'], ['itae', 'ITAE'],
];
/** CHG-200 (final test #7; C6): the other quantities the tables name, in the trends' words. */
const QUANTITY_WORDS: Record<string, string> = {
  t10: '10 % time', t50: '50 % time', t90: '90 % time', mae_time: 'Mean absolute error', rmse_time: 'RMS error',
  prediction_rmse: 'Prediction RMS error', fit_improvement: 'Fit improvement',
};
const KEY_LABEL = new Map(KEY_RESULT_IDS);
/** A quantity's name in words: the key results' names, then the words above, else the id in sentence case. */
export const quantityLabel = (id: string): string => KEY_LABEL.get(id) ?? QUANTITY_WORDS[id] ?? codeLabel(id);

const MODEL_PARAMETER_IDS = new Set(['process_gain', 'integrating_gain', 'dead_time', 'time_constant', 'time_constant_2', 'damping_ratio', 'natural_frequency']);

export interface KeyResult { id: string; label: string; text: string; applicable: boolean; method: string; pathId: string }

export function keyResults(metrics: ResponseQuantity[] | undefined): KeyResult[] {
  const out: KeyResult[] = [];
  for (const [id, label] of KEY_RESULT_IDS) {
    const q = metricOf(metrics, id);
    if (!q) continue;
    out.push({ id, label, text: quantityText(q), applicable: q.value != null, method: q.method, pathId: q.pathId });
  }
  return out;
}

export interface ResultSummary {
  family: string | null;
  modelState: string;
  headline: string;
  /** CHG-195: `value` (with its unit) and `spread` (the ±, or null) are the result row's two lines; `text` is both. */
  parameters: Array<{ label: string; text: string; value: string; spread: string | null }>;
  validation: { state: string; text: string };
  identifiability: string;
}

const familyOf = (metrics: ResponseQuantity[] | undefined): string | null => {
  for (const q of metrics ?? []) {
    if (!MODEL_PARAMETER_IDS.has(q.quantityId) || q.value == null) continue;
    const m = /^MODEL_(\w+)$/.exec(q.method ?? '');
    if (m) return m[1];
  }
  return null;
};

export function resultSummary(result: ResponseEventDetail['result'], metrics: ResponseQuantity[] | undefined): ResultSummary {
  const family = familyOf(metrics);
  const modelState = (result.model_state || 'NONE').toUpperCase();
  const d = result.subgates?.D;
  const e = result.subgates?.E;
  const parameters = keyResults(metrics).filter(k => MODEL_PARAMETER_IDS.has(k.id) && k.applicable).map(k => {
    const q = metricOf(metrics, k.id)!;
    const unit = typographicUnit(q.unit);
    return { label: k.label, text: k.text, value: `${fmt(q.value!)}${unit ? ` ${unit}` : ''}`, spread: q.uncertainty != null ? `±\u00a0${fmt(q.uncertainty)}` : null };
  });
  const eReason = humanise(e?.outputs?.reason as string | undefined);
  const eVerdict = humanise(e?.outputs?.verdict as string | undefined);
  const validation = { state: e?.state ?? 'NOT_RUN', text: [sentence(humanise(e?.state ?? 'NOT_RUN')), eVerdict || eReason].filter(Boolean).join(' · ') };
  // CHG-165: with a model, the result row says it once (family, parameters, state pill); the estimator is on Steps & data
  let identifiability = '';
  if (!(family && d?.state === 'ESTIMATED')) {
    const reason = humanise((d?.outputs?.reason as string | undefined) || result.finding);
    identifiability = `No model was estimated${reason ? `: ${reason}` : ''}. The observed quantities, if any, are reported without a fit.`;
  }
  return {
    family, modelState,
    headline: family ? `${family} model` : 'No model estimated',
    parameters, validation, identifiability,
  };
}

/** CHG-105: how long the list's events and their charts are kept (null days = for ever); one type, the API's (CHG-196). */
export type { ResponseRetention };

const dayCount = (days: number) => `${days} day${days === 1 ? '' : 's'}`;
const keptFor = (days: number | null) => (days == null ? 'while the event is kept' : dayCount(days));

/**
 * CHG-105: the one statement shown when an event's charts are not stored. G12 charts are event-keyed and cannot be
 * rebuilt, so it never offers a reconstruction; the result and quantities stay valid.
 */
export function chartsAbsentCopy(captureState: string | undefined, retention: ResponseRetention | undefined): string {
  if (!retention) return 'This event\'s charts are no longer stored and cannot be rebuilt; its result and quantities are complete.';
  if (captureState === 'CENSORED') {
    // CHG-196: a censored event's charts follow the event (censoredDays); censoredChartHours is never read
    return retention.censoredDays == null
      ? 'Censored events keep their charts as long as the event.'
      : `Censored events keep their charts, result and quantities for ${dayCount(retention.censoredDays)}.`;
  }
  // CHG-199: an accepted event's charts have their own days (acceptedChartDays; null or an older server = the event's days)
  return `Accepted events keep their charts ${keptFor(retention.acceptedChartDays ?? retention.acceptedDays)}. This event's are not stored (older than that, or recorded before charts were kept) and cannot be rebuilt; its result and quantities are complete.`;
}

export const SUBGATE_NAMES: Array<[string, string]> =[['A', 'Eligibility'], ['B', 'Event capture'], ['C', 'Observed metrics'], ['D', 'Estimation'], ['E', 'Validation'], ['F', 'Controller / frequency'], ['G', 'Model comparison'], ['H', 'Advisory']];

export interface SubgateStep { key: string; name: string; state: string; tone: CpmTone; reason: string; outputs: Array<[string, unknown]> }

export function subgateSteps(subgates: Record<string, ResponseSubgate> | undefined): SubgateStep[] {
  return SUBGATE_NAMES.map(([key, name]) => {
    const sg = subgates?.[key];
    const state = sg?.state ?? 'NOT_RUN';
    const outputs = Object.entries(sg?.outputs ?? {});
    return { key, name, state, tone: stateTone(state), reason: humanise(sg?.outputs?.reason as string | undefined), outputs: outputs.filter(([k]) => k !== 'reason') };
  });
}
