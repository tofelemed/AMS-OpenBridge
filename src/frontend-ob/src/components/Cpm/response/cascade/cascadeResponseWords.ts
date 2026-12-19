/**
 * CHG-337 (loop types Phase 6B round 1, plan 5.2 "System Response: inner / outer model for a pair; speed ratio"): the System
 * Response words for a cascade member, as plain functions. The shared words (RESPONSE_WORD, SPEED_RATIO_*, cascade states) are
 * the foundation's (looptypes/cascadeWords); this file adds only what System Response alone needs. Nothing here derives a number.
 */
import type { CpmResponseCascade, PairResponseRecord, RoleDefaults } from '../../../../api/cpm/looptypes';
import { plainNumber } from '../../evidence/format';
import { responseTypeWord } from '../../looptypes/structureTypeWords';
import { healthCensorWord } from '../../looptypes/r02Words';
import { dutyModeWord } from '../../registry/wizard/requiredDuty';
import { RESPONSE_WORD, SPEED_BASIS_WORD, SPEED_RATIO_REASON, SPEED_RATIO_WORD, wordOf, type LtTone } from '../../looptypes/cascadeWords';

/** The cascade codes of System Response (event type, censor reason) in plain words; null for any other code. CHG-389 (round 2b):
 * also the Phase 5 censor reasons and inputs (split point crossed / at the split point, not selected, the feedforward moved). */
export const cascadeCodeWord = (code: string | null | undefined): string | null => {
  const c = (code ?? '').trim().toUpperCase();
  // CHG-432 (loop types R02 screens, R02 H4 / H10): the health censor reasons, with the device the engine names
  return c === 'CASCADE_SP_STEP' || c === 'CASCADE_NOT_CLOSED' ? RESPONSE_WORD[c] : responseTypeWord(c) ?? healthCensorWord(code);
};

/** The `cascade` object of an event's stored result, or null (a loop in no cascade, an older engine, a malformed value). */
export function eventCascadeOf(result: Record<string, unknown> | undefined | null): CpmResponseCascade | null {
  const c = result?.cascade;
  return c && typeof c === 'object' && !Array.isArray(c) ? (c as CpmResponseCascade) : null;
}

/** How a model's effective time was found. */
export const EFFECTIVE_BASIS_WORD: Record<string, string> = {
  DEAD_TIME_PLUS_LAGS: 'Dead time plus time constants',
  CLOSED_LOOP_T63: '63 % time of the response',
  INTEGRATING_WITHOUT_T63: 'Integrating, no 63 % time',
};

/** A role's word for one side of the pair. */
export const sideWord = (model: 'INNER' | 'OUTER'): string => (model === 'INNER' ? 'Slave' : 'Master');

/** The tone of a speed ratio state: good and acceptable are neutral, too close needs a look, not resolvable is muted. */
export const speedTone = (state: string | null | undefined): LtTone =>
  state === 'POOR' ? 'warn' : state === 'GOOD' || state === 'ACCEPTABLE' ? 'plain' : 'muted';

export interface SpeedBand { good: number | null; preferred: number | null; poorMax: number | null }

/** The ratio's bands: the record's own thresholds first, else the role defaults; null when neither is known. */
export function speedBand(record: Pick<PairResponseRecord, 'thresholds'> | null | undefined, defaults?: RoleDefaults | null): SpeedBand | null {
  const t = record?.thresholds;
  const p = defaults?.pair;
  const n = (v: unknown) => (typeof v === 'number' && Number.isFinite(v) ? v : null);
  const band: SpeedBand = {
    good: n(t?.good) ?? n(p?.speed_ratio_good?.value),
    preferred: n(t?.preferred) ?? n(p?.speed_ratio_preferred?.value),
    poorMax: n(t?.poorMax) ?? n(p?.speed_ratio_poor_max?.value),
  };
  return band.good == null && band.preferred == null && band.poorMax == null ? null : band;
}

/** "Good from 4 · preferred 10 · too close at or below 3". */
export function speedBandText(b: SpeedBand): string {
  return [
    b.good != null ? `Good from ${plainNumber(b.good)}` : null,
    b.preferred != null ? `preferred ${plainNumber(b.preferred)}` : null,
    b.poorMax != null ? `too close at or below ${plainNumber(b.poorMax)}` : null,
  ].filter(Boolean).join(' · ');
}

/** The ratio in words: value and state, or "Not resolvable" with its reason and the lower bound when the record has one. */
export function speedRatioText(r: Pick<PairResponseRecord, 'speedRatio' | 'speedRatioState' | 'speedRatioReason' | 'ratioLowerBound' | 'speedRatioBasis'>) {
  const resolvable = r.speedRatioState !== 'NOT_RESOLVABLE' && typeof r.speedRatio === 'number' && Number.isFinite(r.speedRatio);
  return {
    value: resolvable ? plainNumber(r.speedRatio!, 2) : null,
    state: r.speedRatioState ? wordOf(SPEED_RATIO_WORD, r.speedRatioState) : 'Not reported',
    tone: speedTone(r.speedRatioState),
    reason: r.speedRatioState === 'NOT_RESOLVABLE' && r.speedRatioReason ? wordOf(SPEED_RATIO_REASON, r.speedRatioReason) : null,
    lowerBound: typeof r.ratioLowerBound === 'number' && Number.isFinite(r.ratioLowerBound) ? `At least ${plainNumber(r.ratioLowerBound, 2)}` : null,
    basis: r.speedRatioBasis ? wordOf(SPEED_BASIS_WORD, r.speedRatioBasis) : null,
  };
}

/** A DCS mode as the plant writes it (CAS, AUT, MAN); "—" when the partner had no fresh data. */
// browser round 20 Dec: the same mode words as the Normal mode fields (Automatic, Cascade ...), not the DCS codes
export const modeText = (mode: string | null | undefined): string => (mode && mode !== 'UNKNOWN' ? dutyModeWord(mode) : '—');
