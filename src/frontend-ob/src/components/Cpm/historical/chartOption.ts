/**
 * The Historical explorer's chart: four lanes on ONE shared time axis.
 *
 * The defect this replaces: the signals chart used an echarts `time` axis, while
 * the mode ribbon and the diagnosis bands were flex rows of EQUAL-WIDTH segments
 * positioned by array index. A band's horizontal position therefore had no
 * relationship to when that window happened, and a gap in evaluation collapsed
 * to nothing instead of reading as a gap. On a screen whose entire job is "the
 * verdict flipped here — what was OP doing there?", the two lanes could not be
 * compared at all.
 *
 * Now mode and verdict are echarts `custom` series drawn from real
 * start/end instants on grids that share the signals' x domain, so a band's
 * WIDTH is its duration, every lane is pinned to the same [from, to] domain, and
 * one linked axisPointer crosses all four.
 *
 * Phase 5 (cpa-ui-fix-plan): rectangle zoom — x across every lane, y on the
 * signals grid only; the box components, the slider and the wheel share state.
 *
 * CHG-334 (loop types Phase 6B): optional extra lanes UNDER the existing ones (the cascade state, one lane per linked
 * device; ./structureLanes builds them), each on its own grid sharing the one time axis, so the crosshair, the slider and
 * the box zoom cover them too. With no extra lane every grid, axis and the height are exactly as before.
 */
import type { CpmKpiRow, CpmTrendPoint } from '../../../api/cpmApi';
import { axisChrome, onStatusInk, plainOption, toneColors, zoomChrome, type ChartPalette } from '../../../charts/chartTheme';
import { pvAxisName } from '../trend/trendOption';
import { escapeHtml } from '../../../utils/escapeHtml';
import type { CpmTone } from '../shared';
import { formatInZone, zoneLabel } from '../evidence/timezone';
import { FULL_ZOOM, boxZoomOption, type ZoomState } from '../../charts/boxZoom';
import { siteAxisTick } from '../../../cpa/siteTime';

/** Grid geometry, in px from the top of the canvas. Lane labels reuse these. */
// CHG-047: the signals lane starts lower and the overlay sits 30 px under it, so the named axes
// ("PV / SP (kg/h)", "OP / VP (%)", the overlay's unit) have their own row instead of overprinting
// the lane above.
export const LANES = {
  signals: { top: 36, height: 190 },
  overlay: { top: 256, height: 80 },
  mode: { top: 352, height: 14 },
  verdict: { top: 374, height: 20 },
  /** v2.5 (1H.6): optional Instrumental health lane (PV eligibility intervals). */
  health: { top: 402, height: 14 },
  axisLabels: 24,
  slider: { height: 20, bottom: 6 },
};
export const CHART_HEIGHT = 464;

/** CHG-334: an extra lane under the existing ones (Cascade, a device): its label, its tooltip name and its runs. */
export interface ExtraLane {
  key: string;
  /** The label at the start of the lane (cut to the gutter); the full name is the tooltip row's. */
  name: string;
  /** The tooltip row's name ("Cascade", "Device FT-101 (PV)"). */
  title: string;
  segments: Segment[];
}

/** CHG-334: each extra lane is as tall as the Mode lane, 8 px under the lane above. */
export const EXTRA_LANE = { height: 14, step: 22 } as const;

/** CHG-334: the top of extra lane i: where the optional health lane sits, or under it when it is drawn. */
export const extraLaneTop = (hasHealth: boolean, i: number): number =>
  LANES.health.top + (hasHealth ? EXTRA_LANE.step : 0) + i * EXTRA_LANE.step;

/**
 * CHG-334: the chart's height - CHART_HEIGHT up to one lane under Result (the room the health lane always had), one step
 * taller for every lane after that, so the time labels and the slider stay under the last lane.
 */
export const chartHeightFor = (hasHealth: boolean, extraCount: number): number =>
  CHART_HEIGHT + Math.max(0, (hasHealth ? 1 : 0) + extraCount - 1) * EXTRA_LANE.step;

/** CHG-334: the extra lanes' series are scaffolding for the axis tooltip, which names their state in its own rows. */
const extraSeriesName = (key: string) => `lane-${key}`;

export interface Segment {
  startMs: number;
  endMs: number;
  tone: CpmTone;
  label: string;
  /** Result marks carry the window id so a click can select it (the list writes the same value). */
  windowEnd?: string | null;
  /** The finding behind the band word, when it adds to it (tooltip only). */
  detail?: string;
}

export interface ChartInput {
  points: CpmTrendPoint[];
  kpiRows: CpmKpiRow[];
  /** CHG-065: `scale` multiplies the stored value for display (a 0–1 fraction shown as %). */
  overlay: { key: string; label: string; unit: string; scale?: number };
  signals: string[];
  modeSegments: Segment[];
  verdictSegments: Segment[];
  /** v2.5 (1H.6): PV instrument eligibility intervals; omitted = no health lane drawn. */
  healthSegments?: Segment[];
  /** CHG-334: lanes under the existing ones (cascade state, device states); omitted or empty = none drawn. */
  extraLanes?: ExtraLane[];
  from: Date;
  to: Date;
  palette: ChartPalette;
  /** v2.5 (2E.2, R14): the PV engineering unit for the EU axis (SP shares it); 'EU' when the registry declares none. */
  pvUnit?: string;
  /** v2.5 (2E.2): the site zone every time is shown in (UTC when undeclared). */
  timeZone?: string;
  /** v2.5 (2E.2): explicit Normalise toggle - every signal on one "fraction of own span" axis, labelled as such. */
  normalize?: boolean;
  /** Phase 5: the current rectangle / slider zoom (percent ranges), so a re-applied option keeps it. */
  zoom?: ZoomState;
  /** CHG-097 (SME review 2 #26): the evaluated window under study, shaded on the signal lane with its meaning. */
  highlight?: { startMs: number; endMs: number; label: string } | null;
}

const num = (v: unknown) => (typeof v === 'number' ? v : null);

/** Series whose values are scaffolding, not readings — excluded from tooltips. */
const HELPER_SERIES = new Set(['pv-min', 'pv-band', 'mode-track', 'verdict-track', 'health-track', 'selected-window']);

/** Which segment (if any) covers an instant. */
const segmentAt = (segs: Segment[], ts: number) =>
  segs.find(s => ts >= s.startMs && ts < s.endMs);

/**
 * Rect renderer for a lane. Clamped to the grid so a zoomed-in view cannot paint
 * a band over the axis gutter.
 */
export function laneRenderer(segments: Segment[], tones: Record<CpmTone, string>, opts: { text?: boolean } = {}) {
  return (
    params: { dataIndex: number; coordSys: { x: number; y: number; width: number; height: number } },
    api: { coord: (v: number[]) => number[] },
  ) => {
    const seg = segments[params.dataIndex];
    if (!seg) return null;
    const cs = params.coordSys;
    const x0 = Math.max(api.coord([seg.startMs, 0])[0], cs.x);
    const x1 = Math.min(api.coord([seg.endMs, 0])[0], cs.x + cs.width);
    if (x1 <= x0) return null;
    const rect = {
      type: 'rect' as const,
      shape: { x: x0, y: cs.y, width: Math.max(1, x1 - x0), height: cs.height },
      style: { fill: tones[seg.tone] },
    };
    // CHG-139: a mode band names its mode when the band is wide enough to hold the word.
    if (!opts.text || !seg.label || x1 - x0 < seg.label.length * 8 + 8) return rect;
    return {
      type: 'group' as const,
      children: [rect, {
        type: 'text' as const, silent: true,
        style: { text: seg.label, x: x0 + 4, y: cs.y + cs.height / 2, textVerticalAlign: 'middle', fill: onStatusInk(), font: '12px sans-serif' },
      }],
    };
  };
}

export function buildChartOption(input: ChartInput) {
  const {
    points, kpiRows, overlay, signals, modeSegments, verdictSegments, healthSegments,
    from, to, palette,
  } = input;
  const { pv, sp, op, vp, tick } = palette;
  const overlayPen = palette.pens[4];
  const tones = toneColors(palette);
  const base = plainOption(palette);
  const axis = axisChrome(palette);
  const axisName = { ...axis.nameTextStyle, fontSize: 12 };

  const domain = { min: from.getTime(), max: to.getTime() };
  const hasHealth = healthSegments != null;
  // CHG-334: the extra lanes' grids follow the health lane's; every lane index below is counted, not written out
  const extras = input.extraLanes ?? [];
  const firstExtra = hasHealth ? 5 : 4;
  const laneCount = firstExtra + extras.length;
  const zoomAxes = Array.from({ length: laneCount }, (_, i) => i);
  const pvUnit = input.pvUnit?.trim() || '';
  const tz = input.timeZone || 'UTC';
  const normalize = !!input.normalize;
  // v2.5 (2E.2, R14): a 400 °C PV and a 0-100 pp OP never share an axis. The signals grid carries
  // an EU axis (PV / SP) and a percentage-point axis (OP / VP); the pp axis is appended AFTER the
  // lane axes so their indices stay put. Normalise collapses both onto "fraction of own span".
  const ppAxisIndex = laneCount;
  // Phase 5: the box zooms x on every lane and y on the signals grid's own axes only (the lanes'
  // 0..1 band axes must never zoom). The slider stays as the coarse x control on the same axes.
  const box = boxZoomOption(
    { xAxisIndex: zoomAxes, yAxisIndex: normalize ? [0] : [0, ppAxisIndex], panOnDrag: true },
    input.zoom ?? FULL_ZOOM,
  );
  const spanOf = (get: (p: CpmTrendPoint) => number | null) => {
    let lo = Infinity, hi = -Infinity;
    for (const p of points) { const v = get(p); if (v != null) { lo = Math.min(lo, v); hi = Math.max(hi, v); } }
    return { lo, hi };
  };
  const norm = (v: number | null, span: { lo: number; hi: number }) =>
    v == null ? null : span.hi > span.lo ? (v - span.lo) / (span.hi - span.lo) : 0;
  const pvGet = (p: CpmTrendPoint) => num(p.pv_avg) ?? num(p.pv);
  const spGet = (p: CpmTrendPoint) => num(p.sp);
  const opGet = (p: CpmTrendPoint) => num(p.op_avg) ?? num(p.op);
  const vpGet = (p: CpmTrendPoint) => num(p.vp_avg) ?? num(p.vp);
  const spans = { pv: spanOf(pvGet), sp: spanOf(spGet), op: spanOf(opGet), vp: spanOf(vpGet) };
  const sig = (name: string) => (normalize ? `${name} (÷ own span)` : name);
  const dataOf = (get: (p: CpmTrendPoint) => number | null, span: { lo: number; hi: number }) =>
    points.map(p => [p.ts, normalize ? norm(get(p), span) : get(p)] as [number, number | null]);
  // Tooltip HTML: the registry unit is user input, escaped here (the axis name is canvas text).
  const unitOf = (name: string) => (name === 'PV' || name === 'SP' ? escapeHtml(pvUnit) : '%');
  const originalAt = (name: string, ts: number): number | null => {
    const p = points.find(pt => pt.ts === ts);
    if (!p) return null;
    return name === 'PV' ? pvGet(p) : name === 'SP' ? spGet(p) : name === 'OP' ? opGet(p) : name === 'VP' ? vpGet(p) : null;
  };

  const overlayData = kpiRows
    .filter(r => r.window_end && typeof r[overlay.key] === 'number')
    .map(r => [new Date(r.window_end!).getTime(), (r[overlay.key] as number) * (overlay.scale ?? 1)]);

  // Every lane pins the SAME min/max, which is what makes a vertical read
  // across them valid even where one lane has no data at all.
  const timeAxis = (gridIndex: number, showLabels: boolean) => ({
    ...axis,
    type: 'time' as const,
    gridIndex,
    ...domain,
    axisLabel: { ...axis.axisLabel, show: showLabels, formatter: siteAxisTick(domain.max - domain.min) },
    axisLine: { ...axis.axisLine, show: showLabels },
    axisTick: { ...axis.axisTick, show: showLabels },
    splitLine: { show: false },
  });

  const laneY = (gridIndex: number) => ({
    type: 'value' as const, gridIndex, min: 0, max: 1, show: false,
  });

  return {
    ...base,
    animation: false,
    grid: [
      { left: 60, right: 60, top: LANES.signals.top, height: LANES.signals.height },
      { left: 60, right: 60, top: LANES.overlay.top, height: LANES.overlay.height },
      { left: 60, right: 60, top: LANES.mode.top, height: LANES.mode.height },
      { left: 60, right: 60, top: LANES.verdict.top, height: LANES.verdict.height },
      ...(hasHealth ? [{ left: 60, right: 60, top: LANES.health.top, height: LANES.health.height }] : []),
      ...extras.map((_, i) => ({ left: 60, right: 60, top: extraLaneTop(hasHealth, i), height: EXTRA_LANE.height })),
    ],
    // The point of the rebuild: one crosshair, four lanes.
    axisPointer: { link: [{ xAxisIndex: 'all' as const }], snap: false },
    graphic: [
      { type: 'text', left: 8, top: LANES.mode.top, style: { text: 'Mode', fill: tick, font: '12px sans-serif' } },
      { type: 'text', left: 8, top: LANES.verdict.top + 4, style: { text: 'Result', fill: tick, font: '12px sans-serif' } },
      // CHG-334: each extra lane names itself in the gutter, cut to fit; the tooltip row carries the full name
      ...extras.map((l, i) => ({
        type: 'text', left: 8, top: extraLaneTop(hasHealth, i),
        style: { text: l.name, fill: tick, font: '12px sans-serif', width: 50, overflow: 'truncate', ellipsis: '…' },
      })),
    ],
    toolbox: box.toolbox,
    dataZoom: [
      ...box.dataZoom,
      {
        ...zoomChrome(palette),
        type: 'slider', xAxisIndex: zoomAxes, filterMode: 'none',
        start: (input.zoom ?? FULL_ZOOM).x.start, end: (input.zoom ?? FULL_ZOOM).x.end,
        height: LANES.slider.height, bottom: LANES.slider.bottom,
      },
    ],
    tooltip: {
      ...base.tooltip,
      trigger: 'axis',
      formatter: (
        params: Array<{ seriesName: string; marker: string; value: [number, number | null] }>,
      ) => {
        if (!params.length) return '';
        const ts = params[0].value?.[0];
        const p = points.find(pt => pt.ts === ts);
        const rows = params
          .filter(x => !HELPER_SERIES.has(x.seriesName) && !x.seriesName.startsWith('lane-'))
          .map(x => {
            const base = x.seriesName.replace(' (÷ own span)', '');
            const isSignal = base === 'PV' || base === 'SP' || base === 'OP' || base === 'VP';
            const v = x.value?.[1];
            if (!isSignal) return `${x.marker} ${x.seriesName}: ${v == null ? '—' : Number(v).toFixed(2)}${x.seriesName === overlay.label ? ` ${escapeHtml(overlay.unit)}` : ''}`;
            const original = typeof ts === 'number' ? originalAt(base, ts) : null;
            const shown = original ?? v;
            const frac = normalize && v != null ? ` (${Number(v).toFixed(2)} of own span)` : '';
            return `${x.marker} ${base}: ${shown == null ? '— (no sample)' : `${Number(shown).toFixed(2)} ${unitOf(base)}`}${frac}`;
          });
        const lo = num(p?.pv_min); const hi = num(p?.pv_max);
        if (lo != null && hi != null) rows.push(`PV range: ${lo.toFixed(2)} – ${hi.toFixed(2)}`);
        // The two lanes join the SAME tooltip rather than carrying their own,
        // so one hover answers "what was the loop doing and what did the engine
        // conclude, at this instant".
        const mode = typeof ts === 'number' ? segmentAt(modeSegments, ts) : undefined;
        const verdict = typeof ts === 'number' ? segmentAt(verdictSegments, ts) : undefined;
        if (mode) rows.push(`Mode: ${mode.label}`);
        if (verdict) rows.push(`Result: ${verdict.label}${verdict.detail ? ` · ${verdict.detail}` : ''}`);
        // CHG-334: the cascade and device lanes join the same tooltip (a device tag is registry input, so escaped)
        for (const l of extras) {
          const seg = typeof ts === 'number' ? segmentAt(l.segments, ts) : undefined;
          if (seg) rows.push(`${escapeHtml(l.title)}: ${escapeHtml(seg.label)}`);
        }
        const when = typeof ts === 'number' ? `${formatInZone(ts, tz)} — ${zoneLabel(tz, ts)}` : String(ts);
        return [`<strong>${when}</strong>`, ...rows].join('<br/>');
      },
    },
    // the time labels sit under the last lane only
    xAxis: Array.from({ length: laneCount }, (_, i) => timeAxis(i, i === laneCount - 1)),
    yAxis: [
      { ...axis, type: 'value', gridIndex: 0, scale: !normalize, ...(normalize ? { min: 0, max: 1 } : {}),
        name: normalize ? 'fraction of own span (normalised)' : pvAxisName(pvUnit), nameTextStyle: axisName,
        splitLine: { lineStyle: { ...axis.splitLine.lineStyle, opacity: 0.2 } } },
      { ...axis, type: 'value', gridIndex: 1, scale: true, name: overlay.unit, nameTextStyle: axisName, splitLine: { show: false } },
      laneY(2),
      laneY(3),
      ...(hasHealth ? [laneY(4)] : []),
      ...extras.map((_, i) => laneY(firstExtra + i)),
      // the percentage-point axis of the signals grid (OP / VP), on the right; absent when normalised
      ...(normalize ? [] : [{ ...axis, type: 'value' as const, gridIndex: 0, scale: true, position: 'right' as const, name: 'OP / VP (%)',
        nameTextStyle: axisName, splitLine: { show: false } }]),
    ],
    series: [
      ...(input.highlight ? [{
        name: 'selected-window', type: 'line', silent: true, xAxisIndex: 0, yAxisIndex: 0, color: overlayPen, data: [] as Array<[number, number]>,
        markArea: { silent: true, itemStyle: { color: overlayPen, opacity: 0.1 },
          label: { show: true, position: 'insideTop' as const, color: tick, fontSize: 12 },
          data: [[{ name: input.highlight.label, xAxis: input.highlight.startMs }, { xAxis: input.highlight.endMs }]] },
      }] : []),
      // PV keeps its envelope: the band is the honest rendering of oscillation
      // inside a decimation bucket. VP gets its own pen — VP tracking OP is a
      // healthy valve, VP staircasing against a smooth OP is stiction.
      ...(signals.includes('pv') && !normalize ? [
        { name: 'pv-min', type: 'line', stack: 'pv-band', silent: true, symbol: 'none', connectNulls: false,
          color: pv, lineStyle: { width: 0 }, data: points.map(p => [p.ts, num(p.pv_min)]) },
        { name: 'pv-band', type: 'line', stack: 'pv-band', silent: true, symbol: 'none', connectNulls: false,
          color: pv, lineStyle: { width: 0 }, areaStyle: { color: pv, opacity: 0.18 },
          data: points.map(p => {
            const lo = num(p.pv_min); const hi = num(p.pv_max);
            return [p.ts, lo != null && hi != null ? hi - lo : null];
          }) },
      ] : []),
      ...(signals.includes('pv') ? [
        { name: sig('PV'), type: 'line', symbol: 'none', connectNulls: false, yAxisIndex: 0, color: pv, lineStyle: { color: pv, width: 2 },
          data: dataOf(pvGet, spans.pv) },
      ] : []),
      ...(signals.includes('sp') ? [
        { name: sig('SP'), type: 'line', symbol: 'none', connectNulls: false, yAxisIndex: 0, color: sp, lineStyle: { color: sp, width: 1, type: 'dashed' },
          data: dataOf(spGet, spans.sp) },
      ] : []),
      ...(signals.includes('op') ? [
        { name: sig('OP'), type: 'line', symbol: 'none', connectNulls: false, color: op, lineStyle: { color: op, width: 1.5 },
          ...(normalize ? {} : { yAxisIndex: ppAxisIndex }), data: dataOf(opGet, spans.op) },
      ] : []),
      ...(signals.includes('vp') ? [
        { name: sig('VP'), type: 'line', symbol: 'none', connectNulls: false, color: vp, lineStyle: { color: vp, width: 1.5 },
          ...(normalize ? {} : { yAxisIndex: ppAxisIndex }), data: dataOf(vpGet, spans.vp) },
      ] : []),
      { name: overlay.label, type: 'line', xAxisIndex: 1, yAxisIndex: 1, symbol: 'circle', connectNulls: false,
        symbolSize: 5, lineStyle: { color: overlayPen, width: 1.5 }, itemStyle: { color: overlayPen },
        data: overlayData },
      {
        name: 'mode-track', type: 'custom', xAxisIndex: 2, yAxisIndex: 2, silent: true,
        renderItem: laneRenderer(modeSegments, tones, { text: true }),
        data: modeSegments.map(s => [s.startMs, 0.5]),
      },
      {
        name: 'verdict-track', type: 'custom', xAxisIndex: 3, yAxisIndex: 3,
        renderItem: laneRenderer(verdictSegments, tones),
        data: verdictSegments.map(s => [s.startMs, 0.5]),
      },
      // v2.5 (1H.6): the health lane is a step band of the PV instrument's eligibility intervals;
      // gaps (not configured / not observed) stay empty — never painted as healthy.
      ...(hasHealth ? [{
        name: 'health-track', type: 'custom' as const, xAxisIndex: 4, yAxisIndex: 4, silent: true,
        renderItem: laneRenderer(healthSegments!, tones),
        data: healthSegments!.map(s => [s.startMs, 0.5]),
      }] : []),
      // CHG-334: an extra lane names its state inside a band wide enough to hold the word, as the Mode lane does
      ...extras.map((l, i) => ({
        name: extraSeriesName(l.key), type: 'custom' as const, xAxisIndex: firstExtra + i, yAxisIndex: firstExtra + i, silent: true,
        renderItem: laneRenderer(l.segments, tones, { text: true }),
        data: l.segments.map(s => [s.startMs, 0.5]),
      })),
    ],
  };
}
