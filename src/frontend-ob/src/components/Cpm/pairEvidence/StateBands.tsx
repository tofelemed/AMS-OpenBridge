/**
 * CHG-335 / CHG-336 (loop types Phase 6B round 1): the state bands under a window's signals - the cascade state over the range
 * (from the window summaries' `cascade`, one read, only for a confirmed cascade member) and each linked device's NE107 state
 * (from the PRM history, one read per device, a handful at most). Drawn with the shared StateBand.
 * Reads nothing more for a loop with no link: the device list is read only once the loop's own links say a device is linked.
 * Shows nothing when neither band has a row; a band whose read fails or is absent on this server simply is not drawn.
 */
import React, { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { getWindowSummaries } from '../../../api/cpm/gates';
import { useDeviceHealthHistories, useLoopDevices } from '../../../hooks/useLoopRelations';
import { useLoopLinks } from '../../../hooks/useLoopTypes';
import { StateBand, type StateBandRow } from '../looptypes/StateBand';
import { cascadeSegments, deviceSegments } from '../looptypes/stateSegments';

export interface Range { from: number; to: number }

/** The signals whose device states the bands show, in this order; at most this many devices. */
const SIGNALS = ['PV', 'VP', 'OP'] as const;
const MAX_DEVICES = 4;

/** The cascade state over the range, from the window summaries that END inside it; null when none carries a cascade. */
export function useCascadeRow(loopId: string | undefined, kind: string, range: Range | null, enabled: boolean): StateBandRow | null {
  const from = range ? new Date(range.from).toISOString() : '';
  const to = range ? new Date(range.to).toISOString() : '';
  const q = useQuery({
    queryKey: ['cpm', 'pair-evidence', 'summaries', loopId ?? '', kind, from, to],
    queryFn: ({ signal }) => getWindowSummaries(loopId!, kind, { from, to, limit: 100 }, signal),
    enabled: enabled && !!loopId && !!range, staleTime: 60_000, retry: false,
  });
  return useMemo(() => {
    if (!range || !q.data) return null;
    const windows = q.data.windows.map(w => ({ windowEnd: w.windowEnd, cascade: w.cascade ?? null }));
    if (!windows.some(w => w.cascade)) return null;
    return { key: 'cascade', name: 'Cascade', segments: cascadeSegments(windows, range), empty: 'No cascade result in this range' };
  }, [q.data, range]);
}

type Wrap = (band: React.ReactElement) => React.ReactNode;
const asIs: Wrap = band => band;

const DeviceRows: React.FC<{ loopId: string; range: Range; lead: StateBandRow[]; label: string; wrap: Wrap }> = ({ loopId, range, lead, label, wrap }) => {
  const devs = useLoopDevices(loopId);
  const list = useMemo(() => {
    const seen = new Set<string>();
    return SIGNALS.flatMap(sig => (devs.bySignal.get(sig) ?? []).map(d => ({ sig, tag: d.device?.tagName ?? d.link.tagKey })))
      .filter(d => {
        if (seen.has(d.tag)) return false;
        seen.add(d.tag);
        return true;
      }).slice(0, MAX_DEVICES);
  }, [devs.bySignal]);
  const histories = useDeviceHealthHistories(list.map(d => d.tag));
  const rows: StateBandRow[] = list.map((d, i) => ({
    key: `device-${d.sig}-${d.tag}`, name: `${d.sig} · ${d.tag}`,
    segments: deviceSegments(histories[i]?.rows ?? [], range),
    empty: histories[i]?.isLoading ? 'Loading…' : 'No state reported in this range',
  }));
  const all = [...lead, ...rows];
  return all.length ? <>{wrap(<StateBand rows={all} from={range.from} to={range.to} label={label} />)}</> : null;
};

/**
 * `lead` rows (the cascade) come first, then the loop's linked devices. Nothing at all when there is no row to draw; `wrap`
 * puts the band in the page's own frame (a titled section, a labelled row) only when there is one.
 */
export const WindowStateBands: React.FC<{ loopId: string; range: Range | null; lead?: StateBandRow[]; label?: string; wrap?: Wrap }> = ({
  loopId, range, lead = [], label = 'States in this window', wrap = asIs,
}) => {
  const links = useLoopLinks(loopId);
  const linked = (links.data ?? []).some(l => (SIGNALS as readonly string[]).includes(l.signalRole.toUpperCase())
    && (!l.validTo || Date.parse(l.validTo) > Date.now()));
  if (!range) return null;
  if (linked) return <DeviceRows loopId={loopId} range={range} lead={lead} label={label} wrap={wrap} />;
  return lead.length ? <>{wrap(<StateBand rows={lead} from={range.from} to={range.to} label={label} />)}</> : null;
};
