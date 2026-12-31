import { describe, expect, it } from 'vitest';
import type { CpmGateMatrix } from '../../../../api/cpm/gates';
import {
  ageText, conditionOf, evidenceOf, isJudged, leadingCauseOf, limitationsOf, nextCheckOf, primaryActionOf, staleAfterMs,
} from './summaryText';
import { diagnosisLabel } from '../../vocabulary';

const v2 = (over: Partial<CpmGateMatrix['verdictV2']> = {}) => ({
  verdictV2: {
    legacy: false, hypotheses: {}, leadingHypothesis: null, scoreSemantics: 'EVIDENCE_SCORE_UNCALIBRATED', resultRevision: 1,
    confirmation: { claimType: '', state: '', reason: '', positiveEvidenceIds: [], contradictions: [], scope: '', nonFollowingDwellS: 0, trackingErrorP95Pp: 0, confirmedAtMs: 0 },
    observations: {},
    ...over,
  },
});

describe('conditionOf', () => {
  it('reads a finding as "<family> <band>"', () => {
    expect(conditionOf('CONFIRMED_OSCILLATION')).toMatchObject({ kind: 'finding', label: 'Oscillation confirmed', tone: 'bad' });
    expect(conditionOf('SUSPECTED_FINAL_ELEMENT_NONLINEARITY').label).toBe('Valve nonlinearity (stiction) suspected');
  });
  it('says why a loop was not judged, in muted tone', () => {
    expect(conditionOf('INSUFFICIENT_DATA')).toMatchObject({ kind: 'insufficient', tone: 'muted' });
    expect(conditionOf('EXCLUDED_MODE')).toMatchObject({ kind: 'excluded', label: 'Excluded: loop not in automatic', tone: 'muted' });
    expect(conditionOf(null).kind).toBe('not-evaluated');
    expect(conditionOf('NOT_EVALUATED').kind).toBe('not-evaluated');
  });
  it('treats NORMAL as healthy', () => {
    expect(conditionOf('NORMAL')).toMatchObject({ kind: 'healthy', tone: 'muted' });   // CHG-193 (sweep D3, owner Q3): normal is neutral
  });
  it('reads a judged window with no fault as a result, in grey: never not evaluated, never healthy (CHG-092)', () => {
    for (const d of ['NO_CALL', 'INSUFFICIENT_EVIDENCE'])
      expect(conditionOf(d)).toEqual({ kind: 'no-fault', label: 'No fault identified', tone: 'muted' });
  });
  it('keeps not enough data apart from no fault', () => {
    expect(conditionOf('INSUFFICIENT_DATA')).toEqual({ kind: 'insufficient', label: 'Not evaluated: not enough data', tone: 'muted' });
  });
  it('names the real exclusion, not always "not in automatic"', () => {
    expect(conditionOf('EXCLUDED_OPERATING_REGION')).toEqual({ kind: 'excluded', label: 'Excluded: outside operating region', tone: 'muted' });
    expect(conditionOf('EXCLUDED_NEW_REASON').label).toBe('Excluded: new reason');
  });
  it('uses the one vocabulary for every diagnosis', () => {
    for (const d of [null, '', 'NOT_EVALUATED', 'PENDING', 'NO_CALL', 'INSUFFICIENT_EVIDENCE', 'INSUFFICIENT_DATA', 'EXCLUDED_MODE', 'EXCLUDED_DATA_QUALITY', 'NORMAL', 'CONFIRMED_OSCILLATION', 'DETECTED_EXCESSIVE_EFFORT'])
      expect(conditionOf(d).label).toBe(diagnosisLabel(d));
  });
  it('says which kinds were judged', () => {
    expect((['finding', 'no-fault', 'healthy'] as const).every(isJudged)).toBe(true);
    expect((['excluded', 'insufficient', 'not-evaluated'] as const).some(isJudged)).toBe(false);
  });
});

describe('limitationsOf', () => {
  it('states what each flag costs, de-duplicated, unknown flags humanised', () => {
    expect(limitationsOf(['NO_VP', 'NO_UPSTREAM_LINKS', 'NO_PEER_LINKS', 'SOMETHING_NEW'])).toEqual([
      'No valve position mapped: a valve cause cannot be confirmed',
      'No upstream or peer links: interaction with other loops not assessed',
      'Something new',
    ]);
    expect(limitationsOf(undefined)).toEqual([]);
  });
  // CHG-457
  it('says what each limit of the score means', () => {
    expect(limitationsOf(['PERSISTENCE_CAP', 'FEW_PERIODS', 'VALVE_NOT_MOVING', 'EFFORT_NOT_SCALED', 'PV_RANGE_SUSPECT', 'AT_LIMIT'])).toEqual([
      'Found in one complete window so far: a finding needs 2 of the last 3',
      'Fewer than 3 full oscillation periods could be checked: too few to confirm',
      'The valve hardly moved: the finding stays detected',
      'No usable PV range: excessive effort stays detected',
      'PV range looks wrong: the PV moves more than this range allows',
      'Valve at a limit for more than half of the window: oscillation, sticking and effort are not judged',
    ]);
  });
  it('words the cascade flag as its cause does, never "Cascade not closed" (CHG-376)', () => {
    expect(limitationsOf(['CASCADE_NOT_CLOSED'])).toEqual([
      'Closed too little to judge the pair: the cascade was closed less than 90 % of the window, so no pair cause is named',
    ]);
  });
});

describe('evidenceOf', () => {
  it('lists present observations, main first then by score, capped', () => {
    const m = v2({ observations: {
      ACTUATOR_STRESS: { present: true, score: 0.31, methodId: '', role: 'SUPPORTING', basis: '' },
      OSCILLATION: { present: true, score: 1, methodId: '', role: 'PRIMARY', basis: '' },
      FREEZE: { present: false, score: 0.5, methodId: '', role: 'PRIMARY', basis: '' },
      LIMIT_OCCUPANCY: { present: true, score: 0, methodId: '', role: 'SUPPORTING', basis: '' },
    } });
    expect(evidenceOf(m)).toEqual([
      { label: 'Sustained oscillation', main: true },
      { label: 'Actuator stress', main: false },
      { label: 'Output at a limit', main: false },
    ]);
    expect(evidenceOf(m, 1)).toHaveLength(1);
  });
  it('is empty on a legacy row', () => {
    expect(evidenceOf(v2({ legacy: true }))).toEqual([]);
  });
});

describe('leadingCauseOf', () => {
  it('names the leading hypothesis, none for NONE/null', () => {
    expect(leadingCauseOf(v2({ leadingHypothesis: 'OSCILLATION_TUNING' }))).toBe('Controller tuning');
    expect(leadingCauseOf(v2({ leadingHypothesis: 'NONE' }))).toBeNull();
    expect(leadingCauseOf(v2())).toBeNull();
  });
});

describe('nextCheckOf', () => {
  const narrative = (recommendation: string | null) => ({ narrative: { selectedFamily: null, statusReason: null, recommendation } });
  it('uses the engine recommendation when there is one', () => {
    expect(nextCheckOf(narrative('Check VP.'), conditionOf('CONFIRMED_OSCILLATION'))).toBe('Check VP.');
  });
  it('falls back to a check that fits the state', () => {
    expect(nextCheckOf(narrative(''), conditionOf('INSUFFICIENT_DATA'))).toMatch(/Window Inspector/);
    expect(nextCheckOf(narrative(null), conditionOf('EXCLUDED_MODE'))).toMatch(/automatic/);
    expect(nextCheckOf(narrative(null), conditionOf('NORMAL'))).toBe('No action needed.');
  });
  it('never sends a no-fault window to its data or its readiness', () => {
    for (const d of ['NO_CALL', 'INSUFFICIENT_EVIDENCE']) {
      const text = nextCheckOf(narrative(null), conditionOf(d));
      expect(text).toMatch(/No fault reached the evidence threshold/);
      expect(text).not.toMatch(/arriving|Wait for the next|readiness/);
    }
  });
  it('says "out of automatic" only of a mode exclusion', () => {
    expect(nextCheckOf(narrative(null), conditionOf('EXCLUDED_OPERATING_REGION'))).not.toMatch(/automatic/i);
    expect(nextCheckOf(narrative(null), conditionOf('EXCLUDED_OPERATING_REGION'))).toMatch(/Historical/);
  });
});

describe('ageText', () => {
  it('uses minutes, hours, then days', () => {
    expect(ageText(12 * 60_000)).toBe('12 min ago');
    expect(ageText(3 * 3600_000)).toBe('3 h ago');
    expect(ageText(4901636547)).toBe('57 days ago');
  });
});

describe('primaryActionOf', () => {
  it('sends you where the next check is done', () => {
    expect(primaryActionOf(conditionOf('INSUFFICIENT_DATA')).target).toBe('windows');
    expect(primaryActionOf(conditionOf('EXCLUDED_MODE')).target).toBe('historical');
    expect(primaryActionOf(conditionOf('CONFIRMED_OSCILLATION')).target).toBe('investigation');
  });
  it('names the Investigation as the place for the why and the action (CHG-098, SME review 2 #21)', () => {
    expect(primaryActionOf(conditionOf('CONFIRMED_OSCILLATION')).label).toBe('Why and what to do → Investigation');
    expect(primaryActionOf(conditionOf('NORMAL')).label).toBe('Why and what to do → Investigation');
  });
  it('sends a no-fault window to the Investigation, not to its samples', () => {
    for (const d of ['NO_CALL', 'INSUFFICIENT_EVIDENCE']) expect(primaryActionOf(conditionOf(d)).target).toBe('investigation');
  });
});

describe('staleAfterMs', () => {
  it('is the window size, 24 h for an unknown kind', () => {
    expect(staleAfterMs('24h')).toBe(24 * 3600_000);
    expect(staleAfterMs('12h')).toBe(12 * 3600_000);
    expect(staleAfterMs('60m')).toBe(3600_000);
    expect(staleAfterMs('weird')).toBe(24 * 3600_000);
  });
});
