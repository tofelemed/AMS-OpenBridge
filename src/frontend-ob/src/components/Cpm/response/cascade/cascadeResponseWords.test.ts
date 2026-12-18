// CHG-337 (loop types Phase 6B round 1): the cascade codes of System Response in words - event type, censor reason, a master's
// path - and the pair record's speed ratio, band and reason.
import { describe, expect, it } from 'vitest';
import type { ResponseEventSummary } from '../../../../api/cpm/response';
import { eventRowView } from '../responseCopy';
import { outputValue, pathHelp, pathLabel, typeLabel } from '../responseLabels';
import { cascadeCodeWord, eventCascadeOf, speedBand, speedBandText, speedRatioText } from './cascadeResponseWords';

const ev = (over: Partial<ResponseEventSummary>): ResponseEventSummary => ({
  eventId: 'e', methodRunId: 'r', eventType: 'SERVO_STEP', pathId: 'OP_TO_PV', t0Ms: 0, tEndMs: null, captureState: 'COMPLETE', censorReason: '',
  evaluationState: 'EVALUATED', eligibility: 'ELIGIBLE', finding: 'RESPONSE_CHARACTERISED', modelState: 'NONE', purpose: 'LIVE', bundleHash: 'b',
  resultRevision: 1, emittedAtMs: null, ...over,
});

describe('System Response cascade words', () => {
  it('names the new event type and censor reason in plain words', () => {
    expect(typeLabel('CASCADE_SP_STEP')).toBe('Set-point step from the master');
    expect(typeLabel('SERVO_STEP')).toBe(typeLabel('SERVO_STEP'));
    expect(cascadeCodeWord('CASCADE_NOT_CLOSED')).toBe('Cascade opened');
    expect(cascadeCodeWord('SERVO_STEP')).toBeNull();
    const censored = eventRowView(ev({ captureState: 'CENSORED', censorReason: 'CASCADE_NOT_CLOSED' }));
    expect(censored.reason).toBe('Cascade opened');
    expect(censored.finding).toBe('Candidate censored · cascade opened');
    expect(outputValue('event_type', 'CASCADE_SP_STEP')).toBe('Set-point step from the master');
  });

  it('a master’s path reads against the slave set point, with the no-valve tooltip; other paths unchanged', () => {
    expect(pathLabel('SLAVE_SP_TO_PV')).toBe('Slave set point → PV');
    expect(pathHelp('SLAVE_SP_TO_PV')).toContain('slave’s set point');
    expect(pathLabel('OP_TO_PV')).toBe('OP → PV');
    expect(pathHelp('OP_TO_PV')).toBeUndefined();
  });

  it('reads the event’s cascade object only when it is an object', () => {
    expect(eventCascadeOf({ cascade: { model: 'INNER' } })).toEqual({ model: 'INNER' });
    expect(eventCascadeOf({})).toBeNull();
    expect(eventCascadeOf({ cascade: 'x' })).toBeNull();
    expect(eventCascadeOf(undefined)).toBeNull();
  });

  it('the band: the record’s thresholds first, else the role defaults, else none', () => {
    const defaults = { contract: 'c', version: 1, roles: {}, pair: { speed_ratio_good: { value: 4 }, speed_ratio_poor_max: { value: 3 } } };
    expect(speedBand({ thresholds: { good: 5, preferred: 10, poorMax: 2 } }, defaults)).toEqual({ good: 5, preferred: 10, poorMax: 2 });
    const fromDefaults = speedBand({ thresholds: null }, defaults)!;
    expect(speedBandText(fromDefaults)).toBe('Good from 4 · too close at or below 3');
    expect(speedBand({ thresholds: null }, null)).toBeNull();
  });

  it('the ratio: value and state, or not resolvable with the reason and the lower bound', () => {
    const good = speedRatioText({ speedRatio: 6.234, speedRatioState: 'GOOD', speedRatioReason: null, ratioLowerBound: null, speedRatioBasis: 'MODEL' });
    expect(good).toMatchObject({ value: '6.2', state: 'Good', tone: 'plain', reason: null, lowerBound: null, basis: 'From the response models' });
    const slow = speedRatioText({ speedRatio: null, speedRatioState: 'NOT_RESOLVABLE', speedRatioReason: 'SAMPLES_TOO_SLOW', ratioLowerBound: 5.5, speedRatioBasis: null });
    expect(slow).toMatchObject({ value: null, state: 'Not resolvable', tone: 'muted', reason: 'Samples too slow to tell the two speeds apart', lowerBound: 'At least 5.5' });
    expect(speedRatioText({ speedRatio: 2, speedRatioState: 'POOR', speedRatioReason: null, ratioLowerBound: null, speedRatioBasis: null }).tone).toBe('warn');
  });
});
