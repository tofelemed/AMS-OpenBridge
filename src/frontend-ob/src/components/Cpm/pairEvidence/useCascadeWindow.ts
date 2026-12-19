/**
 * CHG-379 (loop types Phase 6B round 2a): a cascade member's window from GET loops/{loopId}/windows/cascade (Phase 4, CHG-349) -
 * the structure valid then, the partner's result of the same window and the engine's exact state runs (`stateSegments`, also on
 * the pair record as `state_segments`, CHG-348). Round 1 drew the cascade band from one mark per window (the window summaries);
 * where a single window is shown (Window Inspector, Evidence Replay) the band now draws the runs inside it. One read per window,
 * only for a confirmed cascade member; a cplm-api without the endpoint (404) or a window without runs falls back to round 1.
 */
import { useQuery } from '@tanstack/react-query';
import { getCascadeWindow, type CascadeWindow } from '../../../api/cpm/looptypes';
import type { StateBandRow } from '../looptypes/StateBand';
import { cascadeRunSegments } from '../looptypes/stateSegments';

export const cascadeWindowKey = (loopId: string, kind: string, windowEnd: string) =>
  ['cpm', 'loops', loopId, 'windows', 'cascade', kind, windowEnd] as const;

export function useCascadeWindow(loopId: string | undefined, kind: string, windowEnd: string | null | undefined, enabled: boolean) {
  return useQuery({
    queryKey: cascadeWindowKey(loopId ?? '', kind, windowEnd ?? ''),
    queryFn: ({ signal }) => getCascadeWindow(loopId!, kind, windowEnd!, signal),
    enabled: enabled && !!loopId && !!windowEnd,
    staleTime: 60_000,
    retry: false,
  });
}

/** The engine's state runs of the window as a band row; null when the window carries none (then the caller falls back). */
export function cascadeRunRow(cw: CascadeWindow | null | undefined, range: { from: number; to: number } | null): StateBandRow | null {
  const runs = cw?.stateSegments ?? cw?.cascade?.state_segments ?? null;
  if (!range || !runs || runs.length === 0) return null;
  const truncated = cw?.stateSegmentsTruncated ?? cw?.cascade?.state_segments_truncated ?? false;
  return {
    key: 'cascade',
    name: 'Cascade',
    segments: cascadeRunSegments(runs, range),
    empty: truncated ? 'Too many changes to draw' : 'No cascade state in this range',
  };
}
