/**
 * CHG-334 (loop types Phase 6B round 1, plan 5.2 "Historical"): the Cascade lane and the device lanes, only for a loop that
 * needs them.
 * - Cascade: from the window results the page ALREADY loads (full rows and summaries now carry `cascade`), through the shared
 *   cascadeSegments (a window's state marked where it ends, the Result lane's rule). Drawn only when a window in the range
 *   carries a cascade state, so a single loop - or an older server - gets no lane.
 * - Devices: one lane per device linked to the loop now (the Loop Registry's links), its NE107 state over time from the PRM
 *   history (deviceSegments: "No comm" keeps the last real state and says so). Drawn only when the device has a state in the
 *   range; a device that never reported, or a read that failed, gets no lane (a missing state never looks healthy).
 * These sit BESIDE the older PV eligibility lane (the engine's own judgement of whether the PV could be used), which stays.
 * CHG-432 (loop types R02 screens): a "PV left out" lane after Cascade - the PV spans each window's result excluded (not usable
 * or in function check, health_lanes.pv_mask), from the full rows the page already loads; drawn only when a window left time out.
 */
import { useMemo } from 'react';
import type { CpmCascadeCompact } from '../../../api/cpm/looptypes';
import type { PrmHistoryRow } from '../../../api/cpm/instruments';
import { useDeviceHealthHistories, useLoopDevices, type SignalDevice } from '../../../hooks/useLoopRelations';
import { cascadeSegments, deviceSegments, maskSegments } from '../looptypes/stateSegments';
import { pvMaskSpansOf, simulationCoverageOf } from '../looptypes/r02Read';
import type { ExtraLane } from './chartOption';

export interface LaneDevice { tagKey: string; tagName: string; roles: string[] }

/** Each linked device once (a device on two signals is one lane naming both), in PV, VP, OP, then other signal order. */
export function laneDevices(bySignal: Map<string, SignalDevice[]>): LaneDevice[] {
  const order = ['PV', 'VP', 'OP'];
  const rank = (r: string) => (order.includes(r) ? order.indexOf(r) : order.length);
  const byTag = new Map<string, LaneDevice>();
  for (const role of [...bySignal.keys()].sort((a, b) => rank(a) - rank(b) || a.localeCompare(b))) {
    for (const d of bySignal.get(role) ?? []) {
      const key = d.link.tagKey;
      const have = byTag.get(key);
      if (have) { if (!have.roles.includes(role)) have.roles.push(role); continue; }
      byTag.set(key, { tagKey: key, tagName: d.device?.tagName ?? key, roles: [role] });
    }
  }
  return [...byTag.values()];
}

export interface LaneInputs {
  windows: Array<{ windowEnd: string | null; cascade?: CpmCascadeCompact | null }>;
  devices: Array<{ device: LaneDevice; rows: PrmHistoryRow[] }>;
  /** CHG-432: the full window rows (their health lanes); absent or empty = no PV mask lane. */
  fullRows?: ReadonlyArray<object>;
  from: number;
  to: number;
  now?: number;
}

/** The extra lanes in order: Cascade first, then one per device; a lane with nothing in the range is left out. */
export function structureLanes({ windows, devices, fullRows, from, to, now }: LaneInputs): ExtraLane[] {
  const lanes: ExtraLane[] = [];
  const cascade = cascadeSegments(windows, { from, to });
  if (cascade.length > 0) lanes.push({ key: 'cascade', name: 'Cascade', title: 'Cascade', segments: cascade });
  // CHG-432: overlapping windows name the same spans; maskSegments merges equal neighbours, so each span is drawn once
  const spans = (fullRows ?? []).flatMap(r => pvMaskSpansOf(r));
  const sim = (fullRows ?? []).map(r => simulationCoverageOf(r)).find(Boolean) ?? null;
  const mask = maskSegments(spans, { from, to }, sim);
  if (mask.length > 0) lanes.push({ key: 'pv-mask', name: 'PV left out', title: 'PV time left out of the calculations', segments: mask });
  for (const { device, rows } of devices) {
    const segments = deviceSegments(rows, { from, to }, now);
    if (segments.length === 0) continue;
    lanes.push({ key: `device-${device.tagKey}`, name: device.tagName, title: `Device ${device.tagName} (${device.roles.join(', ')})`, segments });
  }
  return lanes;
}

/** The lanes for the page: two shared reads for the devices (links, device list) plus one PRM history per linked device. */
export function useStructureLanes(loopId: string | undefined, windows: LaneInputs['windows'], from: Date, to: Date,
  fullRows?: ReadonlyArray<object>): ExtraLane[] {
  const { bySignal } = useLoopDevices(loopId);
  const devices = useMemo(() => laneDevices(bySignal), [bySignal]);
  const histories = useDeviceHealthHistories(devices.map(d => d.tagKey));
  // The hook answers a fresh wrapper (and a fresh empty list while loading) every render, so the lanes are keyed on what the
  // rows ARE: each device's read state, row count and first / last row. The chart option is rebuilt only when that changes.
  const rowsSig = histories
    .map(h => `${h.tag}:${h.isError ? 'x' : ''}:${h.rows.length}:${h.rows[0]?.observationId ?? ''}:${h.rows[h.rows.length - 1]?.observationId ?? ''}`)
    .join('|');
  return useMemo(
    () => structureLanes({
      windows, fullRows, from: from.getTime(), to: to.getTime(),
      devices: devices.flatMap((device, i) => (histories[i] && !histories[i].isError ? [{ device, rows: histories[i].rows }] : [])),
    }),
    // eslint-disable-next-line react-hooks/exhaustive-deps -- rowsSig stands for `histories` (see above)
    [windows, fullRows, devices, from, to, rowsSig]);
}
