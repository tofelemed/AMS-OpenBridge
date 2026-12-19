// CHG-439 (loop types R02, workstream C): a device's last report, its age and the exact diagnostic of the state chip.
import { describe, expect, it } from 'vitest';
import type { InstrumentHealth } from '../../../../api/cpm/instruments';
import { diagnosticText, freshnessWord, hasFreshness, lastReportAt, reportAge } from './freshness';

const h = (p: Record<string, unknown>) => ({ noComm: false, ...p }) as InstrumentHealth;

describe('instrument freshness', () => {
  it('says the age of the last report from its time, else from the read', () => {
    const now = Date.parse('2026-12-19T12:00:00Z');
    expect(reportAge(h({ lastObservedAt: '2026-12-19T09:00:00Z' }), now)).toBe('3 h ago');
    expect(reportAge(h({ observationAgeSeconds: 120 }), now)).toBe('2 min ago');
    expect(reportAge(h({}), now)).toBe('');
    expect(lastReportAt(h({ lastObservedAt: '2026-12-19T09:00:00Z' }))).toBe('2026-12-19T09:00:00Z');
  });

  it('knows a device that sends only on a change, and an older answer without the fields', () => {
    expect(freshnessWord(h({ freshnessBasis: 'CHANGE_ONLY' }))).toBe('Changes only');
    expect(freshnessWord(h({ freshnessBasis: 'IMPORTED' }))).toBeNull();
    expect(hasFreshness(h({ freshnessBasis: null }))).toBe(true);
    expect(hasFreshness(h({}))).toBe(false);
    expect(hasFreshness(null)).toBe(false);
  });

  it('gives the exact diagnostic while the state is not OK', () => {
    expect(diagnosticText(h({ state: 'F', faultCode: '30', faultDescription: 'Sensor break' }))).toBe('30 (F): Sensor break');
    expect(diagnosticText(h({ state: 'C', faultDescription: 'Simulation active' }))).toBe('(C): Simulation active');
    expect(diagnosticText(h({ state: 'OK', faultCode: '30', faultDescription: 'old' }))).toBeNull();
    expect(diagnosticText(h({ state: 'M' }))).toBeNull();
  });
});
