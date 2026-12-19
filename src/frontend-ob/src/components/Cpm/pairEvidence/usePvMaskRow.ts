/**
 * CHG-432 (loop types R02 screens, R02 workstream C): the PV time a window's result left out (health_lanes.pv_mask: "PV not
 * usable" / "PV in function check", the exact PRM text and "Simulation not verified" in the tooltip), as one more row of the
 * existing state band (Window Inspector, Evidence Replay). Read only for a loop with a device link in force (the loop's links
 * are a shared read), from the window's full row (the shared cached useWindowAt read); null when nothing was left out, on an
 * older engine, or on a cplm-api that does not pass the health lanes through.
 */
import { useMemo } from 'react';
import { useLoopLinks } from '../../../hooks/useLoopTypes';
import { useWindowAt } from '../evidence/useWindowAt';
import type { StateBandRow } from '../looptypes/StateBand';
import { maskSegments } from '../looptypes/stateSegments';
import { pvMaskSpansOf, simulationCoverageOf } from '../looptypes/r02Read';

export const PV_MASK_ROW_NAME = 'PV left out';

/** The band row from a window's full row (pure, for tests); null when the row left no PV time out. */
export function pvMaskRow(row: object | null | undefined, range: { from: number; to: number } | null): StateBandRow | null {
  if (!range) return null;
  const segments = maskSegments(pvMaskSpansOf(row), range, simulationCoverageOf(row));
  return segments.length ? { key: 'pv-mask', name: PV_MASK_ROW_NAME, segments } : null;
}

export function usePvMaskRow(loopId: string, kind: string, windowEnd: string | null | undefined, range: { from: number; to: number } | null): StateBandRow | null {
  const links = useLoopLinks(loopId);
  const linked = (links.data ?? []).some(l => !l.validTo || Date.parse(l.validTo) > Date.now());
  const at = useWindowAt(linked && windowEnd && range ? loopId : undefined, kind, windowEnd ?? null);
  return useMemo(() => pvMaskRow(at.row, range), [at.row, range]);
}
