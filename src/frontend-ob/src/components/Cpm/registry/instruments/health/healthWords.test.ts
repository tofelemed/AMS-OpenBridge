// CHG-339: the pure rules of the device-health screens - the 14-day guard, the watched words, the effects read (server paging
// without an effect filter, one large read filtered here with one) and the addresses that keep the Instruments tab's own query.
import { describe, expect, it } from 'vitest';
import type { HealthEffectItem } from '../../../../../api/cpm/looptypes';
import {
  EFFECT_DEFAULTS, EFFECT_SCAN, effectQuery, effectRows, healthEffectsHref, healthModeHref, historyModeWord, instrumentsHref, isMissing,
  needsShortWatchAck, PAGE_SIZE, parsePeriod, periodFrom, watchedWord,
} from './healthWords';

const item = (loopId: string, effects: string[]): HealthEffectItem => ({
  loopId, windowKind: 'LONG_12H', windowStart: '2026-12-18T00:00:00Z', windowEnd: '2026-12-18T12:00:00Z', healthMode: 'WATCH', applied: false,
  changed: ['diagnosis'], effects,
});

describe('healthWords', () => {
  it('asks for the shorter-watch confirmation only when switching to use in results before 14 days', () => {
    expect(needsShortWatchAck('ENFORCE', 13.9)).toBe(true);
    expect(needsShortWatchAck('ENFORCE', null)).toBe(true);
    expect(needsShortWatchAck('ENFORCE', 14)).toBe(false);
    expect(needsShortWatchAck('WATCH', 2)).toBe(false);
    expect(needsShortWatchAck(null, 2)).toBe(false);
  });

  it('says how long a place has been watched', () => {
    expect(watchedWord(null)).toBe('Not watched yet');
    expect(watchedWord(0.4)).toBe('Less than a day');
    expect(watchedWord(1)).toBe('1 day');
    expect(watchedWord(9.7)).toBe('9 days');
  });

  it('names a history step; a unit with no setting follows the site', () => {
    expect(historyModeWord('ENFORCE', true)).toBe('Use in results');
    expect(historyModeWord(null, true)).toBe('Follows the site');
    expect(historyModeWord(null, false)).toBe('Watch only');
  });

  it('reads one server page without an effect filter, and the newest 1000 with one', () => {
    const from = '2026-12-12T00:00:00.000Z';
    expect(effectQuery({ ...EFFECT_DEFAULTS, hpage: '3', hunit: 'u1001', happlied: 'no', hloop: ' FIC1 ' }, from))
      .toEqual({ unit: 'u1001', loopId: 'FIC1', applied: false, from, limit: PAGE_SIZE, offset: 2 * PAGE_SIZE });
    expect(effectQuery({ ...EFFECT_DEFAULTS, hpage: '3', heffect: 'LIMITED' }, from))
      .toEqual({ unit: undefined, loopId: undefined, applied: undefined, from, limit: EFFECT_SCAN, offset: 0 });
  });

  it('pages the server rows, or filters and pages the large read by effect', () => {
    const items = [item('A', ['LIMITED']), item('B', ['NO_COMM']), item('C', ['LIMITED', 'NO_COMM'])];
    expect(effectRows(items, 120, { ...EFFECT_DEFAULTS, hpage: '2' })).toEqual({ rows: items, pageCount: 3, page: 2 });
    const hit = effectRows(items, 3, { ...EFFECT_DEFAULTS, heffect: 'NO_COMM', hpage: '9' });
    expect(hit.rows.map(r => r.loopId)).toEqual(['B', 'C']);
    expect(hit.page).toBe(1);
  });

  it('keeps the period start stable within a minute', () => {
    const now = Date.parse('2026-12-19T10:00:30Z');
    expect(periodFrom('7d', now)).toBe('2026-12-12T10:00:00.000Z');
    expect(periodFrom(parsePeriod('bogus'), now)).toBe(periodFrom('7d', now));
    expect(parsePeriod('90d')).toBe('90d');
  });

  it('keeps the tab’s query on the way out and drops the sub-page’s own keys on the way back', () => {
    const at = new URLSearchParams('tab=instruments&dq=FT1&site=hdpe&hunit=u1001&hpage=2&loop=X');
    expect(healthModeHref(at)).toBe('/cpm/registry/instruments/health?tab=instruments&dq=FT1&site=hdpe');
    expect(healthEffectsHref(at, { hunit: 'u2001', hperiod: '7d' })).toBe('/cpm/registry/instruments/health/effects?tab=instruments&dq=FT1&site=hdpe&hunit=u2001');
    expect(instrumentsHref(at)).toBe('/cpm/registry?tab=instruments&dq=FT1&site=hdpe');
    expect(instrumentsHref('')).toBe('/cpm/registry?tab=instruments');
  });

  it('reads a 404 as not available yet', () => {
    expect(isMissing({ status: 404 })).toBe(true);
    expect(isMissing({ status: 500 })).toBe(false);
    expect(isMissing(null)).toBe(false);
  });
});
