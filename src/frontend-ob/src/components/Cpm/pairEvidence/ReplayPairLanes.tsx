/**
 * CHG-336 (loop types Phase 6B round 1, plan 5.2 "Evidence Replay: partner trend under the loop's trend; state bands"): what
 * Replay gains under the loop's chart.
 * - For a confirmed cascade member: the partner's PV / SP / OP / VP over the same window, drawn by the replay chart's own option
 *   builder (same axes, pens and tooltip), on the window's exact range, with the replay cursor at the same instant. The partner
 *   is read from the historian's bucketed trend (one read), not a second raw slice.
 * - The state bands over the window: the cascade state (from the window summaries' `cascade`, a cascade member only) and the
 *   linked devices' NE107 states.
 * A loop in no structure and with no linked device gains nothing; a partner without samples says so in one muted line.
 * CHG-379 (round 2a): the cascade band draws the engine's state runs inside the replayed window (GET loops/{id}/windows/cascade,
 * Phase 4 state segments) instead of one mark per window; a window without runs (older result, older cplm-api) keeps round 1's
 * marks from the window summaries.
 * CHG-432 (loop types R02 screens): a "PV left out" row under the cascade row - the PV time the window's result excluded.
 */
import React, { useMemo } from 'react';
import ReactECharts from 'echarts-for-react';
import type { CpmTrendPoint } from '../../../api/cpm/kpis';
import { chartPalette, useChartTheme } from '../../../charts/chartTheme';
import { useCpmLoops, useCpmTrend } from '../../../hooks/useCpm';
import { useLoopMembership } from '../../../hooks/useLoopRelations';
import { loopSeries } from '../../../utils/loopSeries';
import { roleInLine } from '../registry/structures/structureWords';
import { buildReplayOption } from '../replay/ReplayChart';
import { QueryGuard } from './PairParts';
import { WindowStateBands, useCascadeRow } from './StateBands';
import { cascadeRunRow, useCascadeWindow } from './useCascadeWindow';
import { usePvMaskRow } from './usePvMaskRow';
import './pairEvidence.css';

/** The replay chart's option for the partner, held to the window's range (its own buckets may start or end inside it). */
export function partnerOption(points: CpmTrendPoint[], cursorTs: number | null, pvUnit: string, timeZone: string, range: { from: number; to: number }) {
  const option = buildReplayOption({ points, cursorTs, phasePlane: false, palette: chartPalette(), pvUnit, timeZone });
  return { ...option, xAxis: { ...(option.xAxis as object), min: range.from, max: range.to } };
}

const PartnerChart: React.FC<{ partnerId: string; role: string; range: { from: number; to: number }; cursorTs: number | null; timeZone: string }> = ({
  partnerId, role, range, cursorTs, timeZone,
}) => {
  const loops = useCpmLoops();
  const pvUnit = loops.data?.loops.find(l => l.loopId.toLowerCase() === partnerId.toLowerCase())?.engineering?.pvUnit ?? '';
  const from = useMemo(() => new Date(range.from), [range.from]);
  const to = useMemo(() => new Date(range.to), [range.to]);
  const trend = useCpmTrend(loopSeries(partnerId), from, to, 600, 'pv,sp,op,vp');
  const points = useMemo(() => trend.data?.points ?? [], [trend.data]);
  const theme = useChartTheme();
  const option = useMemo(() => partnerOption(points, cursorTs, pvUnit, timeZone, range),
    // eslint-disable-next-line react-hooks/exhaustive-deps -- theme is a recompute trigger: the palette is read from CSS variables that change with it.
    [points, cursorTs, pvUnit, timeZone, range, theme]);
  return (
    <section className="pe-section" aria-label={`Partner loop ${partnerId} over this window`} data-testid="partner-replay">
      <div className="pe-section__head">
        <h3 className="cpm-panel-title">Partner loop</h3>
        <span className="lt-mono">{partnerId}</span>
        <span className="pe-section__sub">{roleInLine('CASCADE', role)}</span>
      </div>
      {trend.isLoading && <p className="pe-section__sub">Loading the partner’s signals…</p>}
      {!trend.isLoading && points.length === 0 && <p className="pe-section__sub">No samples for {partnerId} in this window.</p>}
      {points.length > 0 && <ReactECharts option={option} style={{ height: 220 }} notMerge />}
    </section>
  );
};

interface Props { loopId: string; kind: string; windowStart: string | null | undefined; windowEnd: string | null | undefined; cursorTs: number | null; timeZone: string }

const Inner: React.FC<Props> = ({ loopId, kind, windowStart, windowEnd, cursorTs, timeZone }) => {
  const { cascade, partnerId } = useLoopMembership(loopId);
  const range = useMemo(() => {
    const from = windowStart ? Date.parse(windowStart) : NaN;
    const to = windowEnd ? Date.parse(windowEnd) : NaN;
    return Number.isFinite(from) && Number.isFinite(to) && to > from ? { from, to } : null;
  }, [windowStart, windowEnd]);
  const cw = useCascadeWindow(loopId, kind, windowEnd, !!cascade && !!range);
  const runRow = useMemo(() => cascadeRunRow(cw.data, range), [cw.data, range]);
  // round 1's per-window marks only when the window has no runs (read once the runs are known to be missing)
  const cascadeRow = useCascadeRow(loopId, kind, range, !!cascade && !runRow && (cw.isError || cw.isSuccess));
  const maskRow = usePvMaskRow(loopId, kind, windowEnd, range);   // CHG-432
  const lead = useMemo(() => [runRow ?? cascadeRow, maskRow].filter((r): r is NonNullable<typeof r> => !!r), [runRow, cascadeRow, maskRow]);
  const partnerRole = cascade?.partners[0]?.role ?? '';
  return (
    <>
      {cascade && partnerId && range && (
        <PartnerChart partnerId={partnerId} role={partnerRole} range={range} cursorTs={cursorTs} timeZone={timeZone} />
      )}
      <WindowStateBands loopId={loopId} range={range} lead={lead} label="States over this window"
        wrap={band => (
          <section className="pe-section" aria-label="States over this window">
            <h3 className="cpm-panel-title">States</h3>
            {band}
          </section>
        )} />
    </>
  );
};

export const ReplayPairLanes: React.FC<Props> = props => <QueryGuard><Inner {...props} /></QueryGuard>;

export default ReplayPairLanes;
