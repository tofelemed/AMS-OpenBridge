// KPI Phase 5: one KPI's daily series — share per day, "no data" (null) when the day had nothing to judge, never 0 %.
import { describe, expect, it } from 'vitest';
import type { FleetKpiTrend } from '../../../api/cpm/fleetKpis';
import { kpiSeries, plantDayLabel, pointLabel, seriesRange } from './kpiTrend';

const T = {
  basis: {} as FleetKpiTrend['basis'], days: 3, anchor: '2026-10-10T12:00:00Z',
  points: [
    { asOf: '2026-10-08T12:00:00Z', monitored: 10, assessed: 0, kpis: [{ key: 'oscillating', count: 0, denominator: 0 }] },
    { asOf: '2026-10-09T12:00:00Z', monitored: 10, assessed: 6, kpis: [{ key: 'oscillating', count: 2, denominator: 6 }] },
    { asOf: '2026-10-10T12:00:00Z', monitored: 10, assessed: 6, kpis: [{ key: 'oscillating', count: 1, denominator: 6 }] },
  ],
} as FleetKpiTrend;

describe('KPI trend series (Phase 5)', () => {
  it('a day with nothing to judge is no data, not 0 %', () => {
    expect(kpiSeries(T, 'oscillating').map(d => d.pct)).toEqual([null, 33.3, 16.7]);
  });
  // CHG-455: "Performing acceptably" is a share of the monitored loops, so a day without results drew a false 0 % bar
  it('a day when no loop was assessed is no data for every KPI judged on assessed loops, not for the coverage KPIs', () => {
    const day = (assessed: number) => ({ asOf: '2026-12-30T12:00:00Z', monitored: 10, assessed, kpis: [
      { key: 'acceptable', count: 0, denominator: 10 }, { key: 'stale', count: 10, denominator: 10 }, { key: 'not-assessable', count: 0, denominator: 10 },
      { key: 'manual-mode', count: 4, denominator: 4 }] });
    const trend = { ...T, points: [day(0), day(6)] } as FleetKpiTrend;
    expect(kpiSeries(trend, 'acceptable').map(d => d.pct)).toEqual([null, 0]);
    expect(kpiSeries(trend, 'stale').map(d => d.pct)).toEqual([100, 100]);
    expect(kpiSeries(trend, 'not-assessable').map(d => d.pct)).toEqual([0, 0]);
    expect(kpiSeries(trend, 'manual-mode').map(d => d.pct)).toEqual([100, 100]);
  });
  it('keeps each day\'s count and denominator for the tooltip and the "matches that day" check', () => {
    expect(kpiSeries(T, 'oscillating')[1]).toMatchObject({ asOf: '2026-10-09T12:00:00Z', count: 2, denominator: 6 });
  });
  it('the range covers only days with data; none at all is null', () => {
    expect(seriesRange(kpiSeries(T, 'oscillating'))).toEqual({ min: 16.7, max: 33.3 });
    expect(seriesRange(kpiSeries(T, 'valve'))).toBeNull();
  });
  it('CHG-102: a stored day is labelled by its plant day (UTC), not by its 00:00 end instant', () => {
    const d = { asOf: '2026-10-11T00:00:00Z', day: '2026-10-10' };
    expect(pointLabel(d)).toBe(new Date('2026-10-10T12:00:00Z').toLocaleDateString(undefined, { day: 'numeric', month: 'short', timeZone: 'UTC' }));
    expect(pointLabel(d, true)).toContain('2026');
    expect(kpiSeries(T, 'oscillating')[0].day).toBeNull();
  });

  it('CHG-102: the plant day label names the zone the days are counted in', () => {
    expect(plantDayLabel(undefined)).toBe('UTC day');
    expect(plantDayLabel({})).toBe('UTC day');
    expect(plantDayLabel({ plantDay: { setting: 'UTC', zone: 'UTC', utcOffset: '+00:00' } })).toBe('UTC day');
    expect(plantDayLabel({ plantDay: { setting: 'local', zone: 'Etc/UTC', utcOffset: '+00:00' } })).toBe('UTC day');
    expect(plantDayLabel({ plantDay: { setting: 'IR', zone: 'Asia/Tehran', utcOffset: '+03:30' } })).toBe('Asia/Tehran day (UTC+03:30)');
    expect(plantDayLabel({ plantDay: { setting: '+03:30', zone: 'UTC+03:30', utcOffset: '+03:30' } })).toBe('UTC+03:30 day');
  });

  it('CHG-106: a plant day that starts at another time names its start', () => {
    expect(plantDayLabel({ plantDay: { setting: 'IR', zone: 'Asia/Tehran', utcOffset: '+03:30', dayStart: '06:00' } }))
      .toBe('Asia/Tehran day from 06:00 (UTC+03:30)');
    expect(plantDayLabel({ plantDay: { setting: 'IR', zone: 'Asia/Tehran', utcOffset: '+03:30', dayStart: '00:00' } }))
      .toBe('Asia/Tehran day (UTC+03:30)');
    expect(plantDayLabel({ plantDay: { setting: 'UTC', zone: 'UTC', utcOffset: '+00:00', dayStart: '06:00' } })).toBe('UTC day from 06:00');
  });
});
