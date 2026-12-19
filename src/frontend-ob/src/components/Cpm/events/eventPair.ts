/**
 * CHG-378 (loop types Phase 6B round 2a, plan 5.2 "Loop Events: cause loop and affected loop on each event; pair events once"):
 * what a Loop Events episode says about a cascade pair problem, from the `pair` block cplm-api adds to pair episodes only
 * (Phase 4 CHG-343). Pure, so every phrase is tested. A pair problem is ONE episode, stored on the loop the engine counted it on;
 * filtering by the other (affected) loop lists the same episode with thisLoopRole AFFECTED - nothing is merged or repeated here.
 * The cause words come from looptypes/cascadeWords (one source).
 * CHG-434 (loop types R02): "slave at a limit or not following" is not decided between the two loops, so it names no cause loop.
 */
import type { CpmEventFrame } from '../../../api/cpmApi';
import { causeWords } from '../looptypes/cascadeWords';

/** Causes that sit on no single loop (the words say the pair), as in pairEvidence/pairWords. */
const PAIR_WIDE = new Set(['CASCADE_NOT_CLOSED', 'TOO_CLOSE_IN_SPEED', 'NOT_DECIDED', 'SLAVE_LIMITED_OR_NOT_FOLLOWING' /* CHG-434 */]);

const same = (a: string | null | undefined, b: string | null | undefined) => !!a && !!b && a.toUpperCase() === b.toUpperCase();

export interface EpisodePairView {
  /** The cause in words, without the loop (the screen names the loop beside it). */
  cause: string;
  /** The loop the cause sits on; null for a cause of the pair as a whole. */
  causeLoop: string | null;
  /** The loops the problem shows on besides the cause loop. */
  affected: string[];
  /** The list is filtered by a loop that is only affected: the episode is counted on another loop. */
  affectedHere: boolean;
  /** The loop the episode is counted on (its own loop). */
  countedOn: string;
  /** One sentence for the tooltip. */
  help: string;
}

/** The pair view of an episode, or null for an episode that is not a pair problem. */
export function episodePair(e: Pick<CpmEventFrame, 'loop_id' | 'pair'>): EpisodePairView | null {
  const p = e.pair;
  if (!p) return null;
  const code = p.cause ?? null;
  const cause = code ? causeWords(code) : 'Cause not decided';
  const causeLoop = code && PAIR_WIDE.has(code) ? null : p.causeLoopId ?? null;
  const affected = (p.affectedLoopIds ?? []).filter(id => !same(id, causeLoop));
  const affectedHere = (p.thisLoopRole ?? '').toUpperCase() === 'AFFECTED';
  const partner = p.partnerLoopId ? ` with ${p.partnerLoopId}` : '';
  const help = `One problem of the cascade${partner}. It is listed once, on ${e.loop_id}; the other loop shows the same episode.`;
  return { cause, causeLoop, affected, affectedHere, countedOn: e.loop_id, help };
}

/** The list row's short line: "Cause LT_FIC10102 · affects LT_TIC10101" (the cause words are in the tooltip). */
export function pairRowLine(v: EpisodePairView): string {
  const parts = [v.causeLoop ? `Cause ${v.causeLoop}` : v.cause];
  if (v.affected.length) parts.push(`affects ${v.affected.join(', ')}`);
  return parts.join(' · ');
}

/** CHG-378: the close reason COUNTED_ON_PARTNER (the problem now belongs to the partner's episode), naming the partner. */
export const COUNTED_ON_PARTNER = 'COUNTED_ON_PARTNER';
export function countedOnWord(e: Pick<CpmEventFrame, 'pair'>): string {
  const partner = e.pair?.partnerLoopId;
  return partner ? `Counted on ${partner}` : 'Counted on the partner loop';
}
export const COUNTED_ON_HELP = 'The problem is now one episode of the cascade pair, counted on the partner loop, so this episode closed.';

/** The Loop Events address with the loop filter set to another loop (the page, its filters and the episode kept). */
export function loopFilterHref(pathname: string, search: string, loopId: string): string {
  const p = new URLSearchParams(search);
  p.set('loop', loopId);
  return `${pathname}?${p.toString()}`;
}
