// CHG-376 (loop types Phase 6B round 2a): the one rule for a cascade's closed time, and the window marks / state runs built on it.
import { describe, expect, it } from 'vitest';
import { cascadeClosure } from './cascadeClosure';
import { causeWords } from './cascadeWords';
import { cascadeRunSegments, windowStateMark } from './stateSegments';

describe('cascadeClosure', () => {
  it('the lab case: 83 % of the window closed, 11 % unknown reads "Mostly closed (93 %)" - the KPI value, never "Cascade closed"', () => {
    const c = cascadeClosure({ shares: { CLOSED: 0.8297, OPEN: 0.0614, UNKNOWN: 0.1089 }, dominantState: 'CLOSED' });
    expect(c.word).toBe('Mostly closed (93 %)');
    expect(c.tone).toBe('warn');
    expect(c.open).toBe(true);
    expect(c.help).toContain('83 % of the window');
    expect(c.help).toContain('judged only when the cascade is closed at least 90 %');
  });
  it('the KPI drill-down copy gives the same words from closedOfKnown', () => {
    expect(cascadeClosure({ closedShare: 0.8297, unknownShare: 0.1089, closedOfKnown: 0.9311 }).word).toBe('Mostly closed (93 %)');
  });
  it('closed at least 95 % of the known time is "Cascade closed", neutral', () => {
    const c = cascadeClosure({ shares: { CLOSED: 0.94, UNKNOWN: 0.05, OPEN: 0.01 } });
    expect(c.word).toBe('Cascade closed');
    expect(c.tone).toBe('plain');
    expect(c.open).toBe(false);
  });
  it('mostly in another state names that state with the closed share', () => {
    expect(cascadeClosure({ shares: { CLOSED: 0.2, OPEN_SLAVE_MANUAL: 0.7, OPEN: 0.1 } }).word).toBe('Slave in manual (closed 20 %)');
  });
  it('no known time is unknown, muted', () => {
    const c = cascadeClosure({ shares: { UNKNOWN: 1 } });
    expect([c.word, c.tone, c.closedOfKnown]).toEqual(['Cascade state unknown', 'muted', null]);
    expect(cascadeClosure(null).word).toBe('Cascade state unknown');
  });
  it('the engine cause CASCADE_NOT_CLOSED no longer says "not closed"', () => {
    expect(causeWords('CASCADE_NOT_CLOSED')).toBe('Closed too little to judge the pair');
  });
});

describe('window marks and state runs', () => {
  it('a window mark follows the rule without its number, so neighbours merge', () => {
    expect(windowStateMark({ dominant_state: 'CLOSED', closed_share: 0.83 })).toEqual({ label: 'Mostly closed', tone: 'warn' });
    expect(windowStateMark({ dominant_state: 'CLOSED', closed_share: 0.97 })).toEqual({ label: 'Cascade closed', tone: 'muted' });
    expect(windowStateMark({ dominant_state: 'OPEN', closed_share: 0.1 })).toEqual({ label: 'Cascade open', tone: 'warn' });
    expect(windowStateMark({ dominant_state: 'OPEN_SLAVE_MANUAL' }).label).toBe('Slave in manual');
  });
  it('state runs are clipped to the range, sorted and merged', () => {
    const range = { from: 1000, to: 5000 };
    const segs = cascadeRunSegments([
      { from_ms: 3000, to_ms: 4000, state: 'OPEN' },
      { from_ms: 0, to_ms: 2000, state: 'CLOSED' },
      { from_ms: 2000, to_ms: 3000, state: 'CLOSED' },
      { from_ms: 4000, to_ms: 9000, state: 'UNKNOWN' },
    ], range);
    expect(segs.map(s => [s.label, s.tone, s.startMs, s.endMs])).toEqual([
      ['Cascade closed', 'muted', 1000, 3000], ['Cascade open', 'warn', 3000, 4000], ['Cascade state unknown', 'muted', 4000, 5000],
    ]);
    expect(cascadeRunSegments(null, range)).toEqual([]);
  });
});
