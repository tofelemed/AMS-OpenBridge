/**
 * CHG-331 (loop types Phase 6B round 1): the cascade-state and device-state bands over time, as segments every chart lane and
 * the DOM StateBand draw the same way (the Historical page's Segment shape: start, end, tone, label, detail).
 * - Cascade: the engine judges a cascade per window; a window's dominant state is marked where the window ENDS, as wide as the
 *   time since the previous window (at most one 15-minute step), the rule of the Result lane (historical/lanes.ts), so
 *   neighbouring windows never overlap and a silence stays a silence. Nothing is re-derived from the modes here.
 * - Device: each PRM row starts a run of its state until the next row; "No comm" keeps the last real state (H1 rule) and is
 *   named beside it; before the first row the state is unknown and nothing is drawn.
 */
import type { CpmTone } from '../shared';
import type { CpmCascadeCompact } from '../../../api/cpm/looptypes';
import type { PrmHistoryRow } from '../../../api/cpm/instruments';
import { NE107_WORD } from '../registry/instruments/deviceWords';
import { cascadeStateHelp, cascadeStateWord, pct } from './cascadeWords';

export interface StateSegment {
  startMs: number;
  endMs: number;
  tone: CpmTone;
  label: string;
  detail?: string;
  windowEnd?: string | null;
}

/** The step at which 12 h / 24 h windows close; the widest a single window mark gets. */
export const WINDOW_STEP_MS = 15 * 60_000;

export interface CascadeWindow { windowEnd: string | null; cascade?: CpmCascadeCompact | null }

/** Closed is neutral (owner rule: normal is never green), unknown muted, every other state amber. */
const cascadeTone = (s: string | null | undefined): CpmTone => (s === 'CLOSED' ? 'muted' : !s || s === 'UNKNOWN' ? 'muted' : 'warn');

export function cascadeSegments(windows: CascadeWindow[], range: { from: number; to: number }): StateSegment[] {
  const dated = windows
    .flatMap(w => {
      const endMs = w.windowEnd ? Date.parse(w.windowEnd) : NaN;
      return Number.isFinite(endMs) && w.cascade ? [{ w, endMs }] : [];
    })
    .sort((a, b) => a.endMs - b.endMs);
  const out: StateSegment[] = [];
  dated.forEach(({ w, endMs }, i) => {
    if (endMs < range.from || endMs > range.to) return;
    const gap = i > 0 ? endMs - dated[i - 1].endMs : WINDOW_STEP_MS;
    const span = gap > 0 ? Math.min(gap, WINDOW_STEP_MS) : WINDOW_STEP_MS;
    const state = w.cascade?.dominant_state ?? 'UNKNOWN';
    const closed = w.cascade?.closed_share;
    const head = out[out.length - 1];
    const label = cascadeStateWord(state);
    const detail = `${cascadeStateHelp(state)}${typeof closed === 'number' ? ` Closed ${pct(closed)} of the window.` : ''}`;
    // neighbours with one state merge, so the band reads as runs
    if (head && head.label === label && head.endMs >= endMs - span) { head.endMs = endMs; head.windowEnd = w.windowEnd; return; }
    out.push({ startMs: endMs - span, endMs, tone: cascadeTone(state), label, detail, windowEnd: w.windowEnd });
  });
  return out;
}

const deviceTone = (state: string | null | undefined, noComm: boolean): CpmTone => {
  if (state === 'F') return 'bad';
  if (state === 'C' || state === 'S' || noComm) return 'warn';
  return 'muted';
};

const stateLabel = (state: string | null | undefined): string =>
  !state ? 'Not checked' : state === 'OK' ? 'OK' : `${state} ${NE107_WORD[state as keyof typeof NE107_WORD] ?? ''}`.trim();

/** A device's state runs over a range from its PRM rows (any order). The last run reaches the range end (or now). */
export function deviceSegments(rows: PrmHistoryRow[], range: { from: number; to: number }, now: number = Date.now()): StateSegment[] {
  const at = (r: PrmHistoryRow) => Date.parse(r.observedAt ?? r.receivedAt);
  const sorted = rows.filter(r => Number.isFinite(at(r))).sort((a, b) => at(a) - at(b));
  const out: StateSegment[] = [];
  let last: string | null | undefined = null;
  const end = Math.min(range.to, now);
  sorted.forEach((r, i) => {
    const startMs = at(r);
    const nextMs = i + 1 < sorted.length ? at(sorted[i + 1]) : end;
    // code 30 (No comm) keeps the last real state; a real state replaces it
    const state = r.commLoss ? last : r.state ?? last;
    if (!r.commLoss) last = r.state ?? last;
    const s = Math.max(startMs, range.from);
    const e = Math.min(nextMs, end);
    if (e <= s) return;
    const label = r.commLoss ? `${stateLabel(state)} · No comm` : stateLabel(state);
    const detail = [r.faultCode, r.faultDescription].filter(Boolean).join(' · ') || undefined;
    const head = out[out.length - 1];
    if (head && head.label === label && head.endMs >= s) { head.endMs = e; return; }
    out.push({ startMs: s, endMs: e, tone: deviceTone(state, r.commLoss), label, detail });
  });
  return out;
}
