/**
 * CHG-377 (loop types Phase 6B round 2a, Performance): the loop-type keys cplm-api adds to a fleet heatmap row (GET
 * fleet/heatmap) - a cascade member's compact cascade copy (the window summary's, plus `own_diagnosis`), the loop's DECLARED
 * normal mode (Loop Registry) and the window's time in that mode. Each key is absent when it does not apply (a loop outside a
 * cascade, a loop without a declared normal mode) and on a cplm-api before this change: absent reads as null.
 */
import type { CpmHeatmapLoop } from '../cpmApi';
import type { CpmCascadeCompact } from './looptypes';

export interface HeatmapLoopTypeKeys {
  cascade?: (CpmCascadeCompact & { own_diagnosis?: string | null }) | null;
  /** AUT / CAS / RCAS / MAN, as declared in the Loop Registry. */
  normalMode?: string | null;
  /** The window's time in the declared normal mode (0..1). */
  normalModePct?: number | null;
}

/** The loop-type keys of a heatmap row (absent = null). */
export const loopTypeKeysOf = (row: CpmHeatmapLoop): HeatmapLoopTypeKeys => {
  const r = row as CpmHeatmapLoop & HeatmapLoopTypeKeys;
  return { cascade: r.cascade ?? null, normalMode: r.normalMode ?? null, normalModePct: r.normalModePct ?? null };
};
