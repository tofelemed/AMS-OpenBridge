// CHG-082 / KPI Phase 2: the Overview arranges the server's figures — every tile with a named denominator, colour only where
// it means something. CHG-155: the state bar is gone, and with it the segment helper.
import { describe, expect, it } from 'vitest';
import type { FleetKpiFigure, FleetKpis } from '../../../api/cpm/fleetKpis';
import { KPI_GROUPS, assessedOf, basisRows, cardOf, denominatorText, detectedOf, figureText, isAsOfNow, kpiTone, pct, reasonLabel, reasonsText, shareText } from './fleetKpiView';

const fig = (key: FleetKpiFigure['key'], count: number, denominator = 100): FleetKpiFigure =>
  ({ key, label: key, count, denominator, denominatorLabel: 'assessed loops', rule: 'r' });

const K: FleetKpis = {
  basis: { windowKind: '24h', freshSeconds: 3600, normalModeMin: 0.95, saturationMax: 0.1, g0CompletenessMin: 0.95,
    g0BadQualityMax: 0.5, findingBands: ['SUSPECTED', 'CONFIRMED'], symptomBands: [], noFaultCodes: [], reference: '' },
  computedAt: '2026-10-10T12:00:00Z', monitored: 20,
  states: { assessed: 12, notAssessable: 4, stale: 3, neverEvaluated: 1 },
  notAssessableByReason: [{ reason: 'INCOMPLETE_DATA', count: 3 }, { reason: 'MANUAL_MODE', count: 1 }],
  assessed: { acceptable: 6, noFaultLimited: 1, finding: 4, symptomOnly: 1, unrecognised: 0 },
  kpis: [],
};

describe('fleet KPI view (CHG-082)', () => {
  it('tiles: green for performing, amber for conditions and a stopped pipeline, muted at zero', () => {
    expect(kpiTone(fig('acceptable', 5))).toBe('good');
    expect(kpiTone(fig('oscillating', 3))).toBe('warn');
    expect(kpiTone(fig('oscillating', 0))).toBe('muted');
    expect(kpiTone(fig('stale', 2))).toBe('warn');
    expect(kpiTone(fig('never-evaluated', 9))).toBe('muted');
    // Emerson: fewer than 10 % of loops out of mode is the target
    expect(kpiTone(fig('normal-mode', 91, 100))).toBe('good');
    expect(kpiTone(fig('normal-mode', 90, 100))).toBe('warn');
  });

  it('names the denominator, the reasons and the basis', () => {
    expect(denominatorText(fig('oscillating', 3, 12))).toBe('of 12 assessed loops');
    expect(pct(3, 12)).toBe(25);
    expect(pct(1, 0)).toBeNull();
    expect(reasonsText(K)).toBe('incomplete data 3 · manual mode 1');
    expect(reasonLabel('SOMETHING_ELSE')).toBe('something else');
  });

  // CHG-455 (owner, 31 Dec 2026): 0 of 0 is "not known", never 0
  it('shows — where no loop was judged, and keeps a real 0', () => {
    expect(figureText(fig('oscillating', 0, 0), 0)).toBe('—');
    expect(figureText(fig('oscillating', 0, 12), 12)).toBe('0');
    expect(figureText(fig('normal-mode', 0, 0), 12)).toBe('—');
    // its base is the monitored loops, so 0 of 241 is only real when a loop was assessed
    expect(figureText(fig('acceptable', 0, 241), 0)).toBe('—');
    expect(figureText(fig('acceptable', 0, 241), 5)).toBe('0');
    // manual loops are measured without being assessed
    expect(figureText(fig('manual-mode', 7, 7), 0)).toBe('7');
    // what could not be judged is a fact of its own
    expect(figureText(fig('not-assessable', 0, 241), 0)).toBe('0');
    expect(shareText(fig('oscillating', 3, 12), 12)).toBe('25 % of 12 assessed loops');
    expect(shareText(fig('oscillating', 0, 0), 0)).toBe('No assessed loops');
    expect(shareText(fig('acceptable', 0, 241), 0)).toBe('No assessed loops');
    // CHG-456: the detected lists are of the assessed loops too
    expect(figureText(fig('oscillating-detected', 0, 241), 0)).toBe('—');
  });

  it('counts the assessed loops of the picture shown, not those of now', () => {
    expect(assessedOf(K)).toBe(12);
    expect(assessedOf({ ...K, states: { ...K.states, assessed: 0 }, performance: { assessed: 9 } as FleetKpis['performance'] })).toBe(9);
  });

  it('names the three cards that are always as of now', () => {
    expect((['not-assessable', 'stale', 'never-evaluated'] as const).every(isAsOfNow)).toBe(true);
    expect((['acceptable', 'normal-mode', 'manual-mode', 'saturated', 'cascade-open'] as const).some(isAsOfNow)).toBe(false);
  });

  // CHG-177 (owner review, Overview v2, answer 3): the Calculation basis sentence, as four rows of How to read's "The cards"
  it('states the basis as three rows, from the served thresholds; the findings have a part of their own', () => {
    expect(basisRows(K)).toEqual([
      ['Each monitored loop', 'Counted once, from its newest 24h result, at most 60 min old. When data stops, the cards keep the last complete picture.'],
      ['In auto mode', 'AUTO / CASCADE ≥ 95 % of the window.'],
      ['Saturated / at limit', 'OP fully open or closed > 10 % of the window.'],
    ]);
    expect(basisRows({ ...K, basis: { ...K.basis, windowKind: '12h', freshSeconds: 1800, normalModeMin: 0.9, saturationMax: 0.2 } }).map(r => r[1]).slice(0, 3))
      .toEqual(['Counted once, from its newest 12h result, at most 30 min old. When data stops, the cards keep the last complete picture.', 'AUTO / CASCADE ≥ 90 % of the window.', 'OP fully open or closed > 20 % of the window.']);
  });

  // CHG-456
  it('knows the detected list of a card, and the card a detected list belongs to', () => {
    expect(detectedOf('valve')).toEqual({ key: 'valve-detected', label: 'Valve problem detected' });
    expect(detectedOf('saturated')).toBeUndefined();
    expect((['oscillating-detected', 'valve-detected', 'effort-detected', 'stale'] as const).map(cardOf)).toEqual(['oscillating', 'valve', 'effort', 'stale']);
  });

  it('groups cover every Overview figure once', () => {
    const keys = KPI_GROUPS.flatMap(g => g.keys);
    expect(new Set(keys).size).toBe(keys.length);
    expect(keys).toEqual(['acceptable', 'normal-mode', 'manual-mode', 'oscillating', 'valve', 'effort', 'saturated', 'not-assessable', 'stale', 'never-evaluated']);
  });
});
