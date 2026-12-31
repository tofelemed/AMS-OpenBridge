/**
 * CHG-455 (owner, 31 Dec 2026): when the figures on a dashboard were calculated, from GET fleet/kpis, and how old that is.
 * - `at`: the window end the performance figures stand for (ms); null = this window kind has no result; undefined = not read
 *   yet. A cplm-api without `pictureAt` gives its newest result.
 * - `late`: the server had to go back to the last complete picture, or the time is older than the served limit (60 min).
 * - `past`: older than one window length (12 h / 24 h): the figures stay, their green and amber no longer say how the plant is.
 * Both turn true by themselves while a page stays open, with no refresh.
 */
import type { FleetKpis } from '../../api/cpm/fleetKpis';
import { useDeadline } from './evidence/useRunClock';
import { staleAfterMs } from './explorer/summary/summaryText';

/** The server's own limit, for an answer that names none. */
export const LATE_AFTER_MS = 60 * 60_000;

export interface ResultTime { at: number | null | undefined; late: boolean; past: boolean }

/** An ISO time in ms; null when absent or unreadable. */
export const timeMs = (ts: string | null | undefined): number | null => {
  const ms = ts ? Date.parse(ts) : NaN;
  return Number.isNaN(ms) ? null : ms;
};

export function useResultTime(k: FleetKpis | undefined, windowKind: string): ResultTime {
  const served = k?.pictureAt === undefined ? k?.newestResultAt : k.pictureAt;
  const at = served === undefined ? undefined : timeMs(served);
  const old = useDeadline(at ?? null, k?.basis?.freshSeconds ? k.basis.freshSeconds * 1000 : LATE_AFTER_MS);
  const past = useDeadline(at ?? null, staleAfterMs(windowKind));
  return { at, late: at != null && (k?.lastPicture === true || old), past };
}
