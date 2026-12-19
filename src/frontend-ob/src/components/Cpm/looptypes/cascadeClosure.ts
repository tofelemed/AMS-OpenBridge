/**
 * CHG-376 (loop types Phase 6B round 2a): ONE rule for how a cascade's closed time reads, used by the loop header, the pair
 * measures, the KPI drill-down rows, Performance and every chip. Round 1 named the window's dominant state ("Cascade closed" at
 * 83 % closed) while the cause said "Cascade not closed" and the KPI counted it open: three words for one window.
 *
 * The number is always the closed share of the time the state was KNOWN (unknown time = no data from one of the loops, left
 * out), the very value the Cascade open KPI compares with its limit (cplm-api Cpm:Kpi:CascadeClosedMin, 0.95):
 * - closed >= 95 % of the known time  -> "Cascade closed"                     (neutral; the KPI does not count it open)
 * - 50 % .. 95 %                       -> "Mostly closed (83 %)"              (amber; the KPI counts it open)
 * - below 50 %                         -> the state it mostly ran in, "Slave in manual (closed 20 %)" (amber)
 * - no known time                      -> "Cascade state unknown"             (muted)
 * The engine's own rule for judging the pair (closed >= 90 % of the whole window, else cause CASCADE_NOT_CLOSED) is a different
 * question; its words ("Closed too little to judge the pair") and the window share sit in the tooltip, never as a second state.
 */
import { cascadeStateWord, pct, type LtTone } from './cascadeWords';

/** The KPI limit (Cpm:Kpi:CascadeClosedMin): below it a measured cascade counts as open. */
export const CASCADE_CLOSED_MIN = 0.95;
/** The engine's limit for judging the pair (Phase 2 cause rule 2, role defaults cause_min_closed_share). */
export const PAIR_JUDGED_MIN = 0.9;

export interface ClosureInput {
  /** The window's state shares (full cascade object); preferred when present. */
  shares?: Partial<Record<string, number>> | null;
  /** Compact copies: closed share of the window, unknown share, closed of known (KPI drill-down rows). */
  closedShare?: number | null;
  unknownShare?: number | null;
  closedOfKnown?: number | null;
  dominantState?: string | null;
}

export interface Closure {
  word: string;
  tone: LtTone;
  /** Closed share of the known time (the KPI's value); null when unknown. */
  closedOfKnown: number | null;
  /** Closed share of the whole window; null when not reported. */
  closed: number | null;
  unknown: number | null;
  /** True when the KPI counts this window's cascade as open. */
  open: boolean;
  /** The detail for the tooltip, plain words. */
  help: string;
}

const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);

/** The state the cascade mostly ran in other than closed / unknown (from the shares), or null. */
function mostlyIn(shares: Partial<Record<string, number>> | null | undefined, fallback?: string | null): string | null {
  const best = Object.entries(shares ?? {})
    .filter(([s, v]) => s !== 'CLOSED' && s !== 'UNKNOWN' && num(v) != null && (v as number) > 0)
    .sort((a, b) => (b[1] as number) - (a[1] as number))[0];
  if (best) return best[0];
  return fallback && fallback !== 'CLOSED' && fallback !== 'UNKNOWN' ? fallback : null;
}

export function cascadeClosure(i: ClosureInput | null | undefined): Closure {
  const closed = num(i?.shares?.CLOSED) ?? num(i?.closedShare);
  const unknown = num(i?.shares?.UNKNOWN) ?? num(i?.unknownShare);
  const known = 1 - (unknown ?? 0);
  const ofKnown = num(i?.closedOfKnown) ?? (closed != null && known > 0.005 ? Math.min(1, closed / known) : null);
  if (ofKnown == null) {
    return {
      word: cascadeStateWord('UNKNOWN'), tone: 'muted', closedOfKnown: null, closed, unknown, open: false,
      help: 'No data from one of the two loops, so the cascade state is not known.',
    };
  }
  const open = ofKnown < CASCADE_CLOSED_MIN;
  const other = ofKnown < 0.5 ? mostlyIn(i?.shares, i?.dominantState) : null;
  const word = !open ? 'Cascade closed'
    : other ? `${cascadeStateWord(other)} (closed ${pct(ofKnown)})`
      : `Mostly closed (${pct(ofKnown)})`;
  const window = closed != null && unknown != null && unknown >= 0.005
    ? ` That is ${pct(closed)} of the window; for ${pct(unknown)} the state was not known (no data from one of the loops).`
    : '';
  const judged = closed != null && closed < PAIR_JUDGED_MIN
    ? ` The pair is judged only when the cascade is closed at least ${pct(PAIR_JUDGED_MIN)} of the window.` : '';
  const help = `Closed ${pct(ofKnown)} of the time its state was known.${window}`
    + ` A cascade closed less than ${pct(CASCADE_CLOSED_MIN)} of that time counts as open.${judged}`;
  return { word, tone: open ? 'warn' : 'plain', closedOfKnown: ofKnown, closed, unknown, open, help };
}

