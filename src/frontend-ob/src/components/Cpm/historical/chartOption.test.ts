// v2.5 Task 2E.2 (spec R14; NR-033): a 400 °C PV and a 0-100 pp OP never share one axis - the
// signals grid carries an EU axis (PV/SP) and a percentage-point axis (OP/VP), both legible;
// the tooltip names every value's unit and shows the sample time in the site zone; an explicit
// Normalise toggle puts everything on "fraction of own span" and SAYS so.
import { describe, it, expect } from 'vitest';
import { chartPalette } from '../../../charts/chartTheme';
import { CHART_HEIGHT, buildChartOption, chartHeightFor, type ChartInput } from './chartOption';

const palette = chartPalette();

function input(over: Partial<ChartInput> = {}): ChartInput {
  const t0 = Date.UTC(2026, 8, 16, 12, 0, 0);
  return {
    points: [0, 1, 2].map(i => ({ ts: t0 + i * 60_000, pv: 400 + i, pv_avg: 400 + i, sp: 401, op: 40 + i, op_avg: 40 + i, vp: 39 + i })),
    kpiRows: [], overlay: { key: 'iae', label: 'IAE', unit: 'EU·s' }, signals: ['pv', 'sp', 'op', 'vp'],
    modeSegments: [], verdictSegments: [], from: new Date(t0), to: new Date(t0 + 180_000), palette,
    pvUnit: '°C', timeZone: 'Asia/Dubai',
    ...over,
  };
}

function seriesByName(o: ReturnType<typeof buildChartOption>, name: string) {
  return (o.series as Array<{ name: string; yAxisIndex?: number; connectNulls?: boolean }>).find(s => s.name === name)!;
}

describe('historical chart axes (R14)', () => {
  it('gives PV/SP the EU axis and OP/VP a separate percentage-point axis', () => {
    const o = buildChartOption(input());
    const yAxis = o.yAxis as Array<{ gridIndex: number; name?: string; position?: string }>;
    const signalsAxes = yAxis.filter(a => a.gridIndex === 0);
    expect(signalsAxes).toHaveLength(2);
    expect(signalsAxes.map(a => a.name)).toEqual(['PV / SP (°C)', 'OP / VP (%)']); // CHG-047: named axes, % not pp
    const pvAxis = yAxis.findIndex(a => a.gridIndex === 0 && a.name === 'PV / SP (°C)');
    const ppAxis = yAxis.findIndex(a => a.gridIndex === 0 && a.name === 'OP / VP (%)');
    expect(seriesByName(o, 'PV').yAxisIndex).toBe(pvAxis);
    expect(seriesByName(o, 'SP').yAxisIndex).toBe(pvAxis);
    expect(seriesByName(o, 'OP').yAxisIndex).toBe(ppAxis);
    expect(seriesByName(o, 'VP').yAxisIndex).toBe(ppAxis);
    expect(yAxis[ppAxis].position).toBe('right');
  });

  it('never bridges a missing sample', () => {
    const o = buildChartOption(input());
    for (const s of o.series as Array<{ type: string; connectNulls?: boolean }>) if (s.type === 'line') expect(s.connectNulls ?? false).toBe(false);
  });

  it('Normalise puts every signal on one "fraction of own span" axis and labels the conversion', () => {
    const o = buildChartOption(input({ normalize: true }));
    const yAxis = o.yAxis as Array<{ gridIndex: number; name?: string }>;
    expect(yAxis.filter(a => a.gridIndex === 0).map(a => a.name)).toEqual(['fraction of own span (normalised)']);
    expect(seriesByName(o, 'PV (÷ own span)')).toBeTruthy();
    const pv = seriesByName(o, 'PV (÷ own span)') as unknown as { data: Array<[number, number | null]> };
    expect(pv.data.map(d => d[1])).toEqual([0, 0.5, 1]);
  });

  it('the tooltip shows units, the site-zone time and the original value even when normalised', () => {
    const o = buildChartOption(input({ normalize: true }));
    const t0 = Date.UTC(2026, 8, 16, 12, 0, 0);
    const fmt = (o.tooltip as { formatter: (p: unknown) => string }).formatter;
    const html = fmt([
      { seriesName: 'PV (÷ own span)', marker: '', value: [t0 + 60_000, 0.5] },
      { seriesName: 'OP (÷ own span)', marker: '', value: [t0 + 60_000, 0.5] },
    ]);
    expect(html).toContain('16:01:00');                 // 12:01Z in Asia/Dubai (UTC+04:00)
    expect(html).toContain('Asia/Dubai');
    expect(html).toContain('PV: 401.00 °C');
    expect(html).toContain('OP: 41.00 %');
  });
});

// CHG-334 (loop types Phase 6B): the Cascade and device lanes sit under the others on the same time axis; with none the chart
// is exactly as before.
describe('extra lanes (CHG-334)', () => {
  const t0 = Date.UTC(2026, 8, 16, 12, 0, 0);
  const lanes = [
    { key: 'cascade', name: 'Cascade', title: 'Cascade', segments: [{ startMs: t0, endMs: t0 + 120_000, tone: 'muted' as const, label: 'Cascade closed' }] },
    { key: 'device-FT1', name: 'FT-1', title: 'Device FT-1 (PV)', segments: [{ startMs: t0, endMs: t0 + 180_000, tone: 'bad' as const, label: 'F <Failure>' }] },
  ];
  type Ax = { gridIndex: number; axisLabel?: { show?: boolean } };

  it('changes nothing without extra lanes', () => {
    const o = buildChartOption(input());
    expect((o.grid as unknown[]).length).toBe(4);
    expect((o.xAxis as Ax[]).map(a => a.axisLabel?.show)).toEqual([false, false, false, true]);
    expect(seriesByName(o, 'OP').yAxisIndex).toBe(4);
    expect(chartHeightFor(false, 0)).toBe(CHART_HEIGHT);
    expect(chartHeightFor(true, 0)).toBe(CHART_HEIGHT);
  });

  it('adds one grid, time axis, band axis and series per lane, keeps the zoom on every lane, and the labels on the last', () => {
    const o = buildChartOption(input({ extraLanes: lanes, healthSegments: [] }));
    expect((o.grid as Array<{ top: number }>).map(g => g.top).slice(4)).toEqual([402, 424, 446]);
    const x = o.xAxis as Ax[];
    expect(x).toHaveLength(7);
    expect(x.map(a => a.axisLabel?.show)).toEqual([false, false, false, false, false, false, true]);
    // the OP / VP axis moves after the lane axes
    expect(seriesByName(o, 'OP').yAxisIndex).toBe(7);
    expect((o.yAxis as Array<{ name?: string }>)[7].name).toBe('OP / VP (%)');
    const lane = seriesByName(o, 'lane-device-FT1') as unknown as { xAxisIndex: number; yAxisIndex: number };
    expect([lane.xAxisIndex, lane.yAxisIndex]).toEqual([6, 6]);
    const slider = (o.dataZoom as Array<{ type: string; xAxisIndex: number[] }>).find(z => z.type === 'slider')!;
    expect(slider.xAxisIndex).toEqual([0, 1, 2, 3, 4, 5, 6]);
    const names = (o.graphic as Array<{ style: { text: string } }>).map(g => g.style.text);
    expect(names).toEqual(['Mode', 'Result', 'Cascade', 'FT-1']);
    expect(chartHeightFor(true, 2)).toBe(CHART_HEIGHT + 44);
  });

  it('names each lane state in the one tooltip, escaped, and lists no lane series as a value', () => {
    const o = buildChartOption(input({ extraLanes: lanes }));
    const fmt = (o.tooltip as { formatter: (p: unknown) => string }).formatter;
    const html = fmt([
      { seriesName: 'PV', marker: '', value: [t0 + 60_000, 401] },
      { seriesName: 'lane-cascade', marker: '', value: [t0, 0.5] },
    ]);
    expect(html).toContain('Cascade: Cascade closed');
    expect(html).toContain('Device FT-1 (PV): F &lt;Failure&gt;');
    expect(html).not.toContain('lane-cascade');
  });
});
