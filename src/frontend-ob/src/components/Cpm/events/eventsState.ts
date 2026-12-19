/**
 * v2.5 Task 1F.2 (spec v6 R10; NR-030) — how an event frame's two states read on screen.
 *
 * CONDITION says whether the episode is still standing (OPEN / CLOSED). AVAILABILITY says
 * whether the newest result could judge the loop at all (OBSERVED / UNOBSERVABLE). They are
 * independent: a loop whose data went bad has an OPEN condition that is UNOBSERVABLE — it has
 * not recovered, we just cannot see it. Rows written before v2.5 carry neither column and are
 * shown as LEGACY availability rather than assumed observed.
 * CHG-434 (loop types R02): plain help for the close reasons DIAGNOSIS_CORRECTED / DEVICE_REPLACED / DEVICE_DECOMMISSIONED and
 * for a valve episode's recovery.
 */
import type { CpmEventFrame } from '../../../api/cpmApi';
import type { CpmTone } from '../shared';
import { diagnosisLabel, phrase } from '../vocabulary';
import { COUNTED_ON_HELP, COUNTED_ON_PARTNER, countedOnWord } from './eventPair';
import { CLOSE_REASON_HELP, VALVE_RECOVERED_HELP } from '../looptypes/r02Words';

/** CHG-434: the valve families (cplm-api EventFrameLifecycle.IsValve), whose recovery needs a window in which the valve moved. */
const VALVE_FAMILY = new Set(['FINAL_ELEMENT_NONLINEARITY', 'STICTION']);

export type ConditionState = 'OPEN' | 'CLOSED';
export type AvailabilityState = 'OBSERVED' | 'UNOBSERVABLE' | 'LEGACY';

export function conditionOf(e: Pick<CpmEventFrame, 'closed_at' | 'condition_state'>): ConditionState {
  if (e.condition_state === 'CLOSED' || e.closed_at !== null) return 'CLOSED';
  return 'OPEN';
}

export function availabilityOf(e: Pick<CpmEventFrame, 'availability_state'>): AvailabilityState {
  if (e.availability_state === 'UNOBSERVABLE') return 'UNOBSERVABLE';
  if (e.availability_state === 'OBSERVED') return 'OBSERVED';
  return 'LEGACY';
}

/** Pill for the availability state; OBSERVED on an open frame needs no pill of its own. */
export function availabilityPill(e: Pick<CpmEventFrame, 'availability_state' | 'closed_at' | 'condition_state'>): { label: string; tone: CpmTone } | null {
  const a = availabilityOf(e);
  if (a === 'UNOBSERVABLE') return { label: 'Unobservable', tone: 'warn' };
  if (a === 'LEGACY') return { label: 'Availability unknown', tone: 'muted' };
  return null;
}

/**
 * CHG-167 (owner review): the panel's one Condition row, in the words of the list's line, as tone + glyph + word. A closed
 * episode says why it closed; an open one says when its newest window could not be judged.
 */
export function conditionView(e: Pick<CpmEventFrame, 'closed_at' | 'condition_state' | 'availability_state' | 'close_reason'> & Pick<Partial<CpmEventFrame>, 'pair'>):
  { label: string; tone: CpmTone; glyph: string } {
  if (conditionOf(e) === 'CLOSED') return { label: e.close_reason ? `Closed · ${closeReasonWord(e)}` : 'Closed', tone: 'muted', glyph: '○' };
  return availabilityOf(e) === 'UNOBSERVABLE'
    ? { label: 'Open · Unobservable', tone: 'warn', glyph: '⊘' }
    : { label: 'Open', tone: 'warn', glyph: '●' };
}

/** CHG-378: why a closed episode closed; COUNTED_ON_PARTNER names the partner the problem is now counted on. */
export const closeReasonWord = (e: Pick<CpmEventFrame, 'close_reason'> & Pick<Partial<CpmEventFrame>, 'pair'>): string =>
  e.close_reason === COUNTED_ON_PARTNER ? countedOnWord(e) : phrase(e.close_reason);

/** A row written before v2.5 has no availability: said beside the condition, never assumed observed. */
export function legacyAvailability(e: Pick<CpmEventFrame, 'availability_state'>): { label: string; tone: CpmTone; glyph: string } | null {
  return availabilityOf(e) === 'LEGACY' ? { label: 'Availability unknown', tone: 'muted', glyph: '?' } : null;
}

/** One line for the detail aside: what the two states mean together. */
export function availabilityCopy(e: CpmEventFrame): string {
  const a = availabilityOf(e);
  const c = conditionOf(e);
  if (a === 'LEGACY') return 'An older record: availability was not tracked separately from the condition.';
  if (c === 'CLOSED') {
    // CHG-434 (loop types R02): the device / correction close reasons and a valve episode's recovery (it needs the valve to move)
    if (e.close_reason && CLOSE_REASON_HELP[e.close_reason]) return CLOSE_REASON_HELP[e.close_reason];
    if (e.close_reason === 'RECOVERED' && VALVE_FAMILY.has(e.family)) return VALVE_RECOVERED_HELP;
    return e.close_reason === 'RECOVERED'
      ? 'Closed by an evaluable, fault-free result with enough qualified support.'
      : e.close_reason === 'FAMILY_CHANGED'
        ? 'Closed because a different fault family took over the loop.'
        : e.close_reason === COUNTED_ON_PARTNER ? COUNTED_ON_HELP   // CHG-378
          : 'Closed.';
  }
  return a === 'UNOBSERVABLE'
    ? 'Still open: the newest window could not be judged (excluded or insufficient data), so the condition has NOT recovered.'
    : 'Open and observed: the newest window still carries the finding.';
}

export function supportCopy(e: Pick<CpmEventFrame, 'qualified_support_ms' | 'window_count'>): string {
  const ms = e.qualified_support_ms ?? 0;
  if (ms <= 0) return `${e.window_count} evaluation window(s)`;
  const h = ms / 3_600_000;
  return `${e.window_count} non-overlapping window(s) · ${h >= 48 ? `${(h / 24).toFixed(1)} d` : `${h.toFixed(1)} h`} of qualified support`;
}

/** Qualified support as one short value: hours, or days from 48 h; "—" when none is recorded (never 0). */
export function supportText(ms: number | null | undefined): string {
  if (ms == null || !(ms > 0)) return '—';
  const h = ms / 3_600_000;
  return h >= 48 ? `${(h / 24).toFixed(1)} d` : `${h.toFixed(1)} h`;
}

export type EventFilterKey = 'all' | 'open' | 'unobservable' | 'unacknowledged' | 'acknowledged' | 'closed';

export const EVENT_FILTERS: { key: EventFilterKey; label: string }[] = [
  { key: 'all', label: 'All' },
  { key: 'open', label: 'Open' },
  { key: 'unobservable', label: 'Open · unobservable' },
  { key: 'unacknowledged', label: 'Unacknowledged' },
  { key: 'acknowledged', label: 'Acknowledged' },
  { key: 'closed', label: 'Closed' },
];

export const isEventFilterKey = (v: string | null): v is EventFilterKey =>
  EVENT_FILTERS.some(f => f.key === v);

export function matchesEventFilter(e: CpmEventFrame, f: EventFilterKey): boolean {
  switch (f) {
    case 'open': return conditionOf(e) === 'OPEN';
    case 'unobservable': return conditionOf(e) === 'OPEN' && availabilityOf(e) === 'UNOBSERVABLE';
    case 'unacknowledged': return e.ack_state === 'UNACKNOWLEDGED' && conditionOf(e) === 'OPEN';
    case 'acknowledged': return e.ack_state === 'ACKNOWLEDGED';
    case 'closed': return conditionOf(e) === 'CLOSED';
    default: return true;
  }
}

/** CHG-192 (owner review item 16): the episode a dialog acts on, under its title: the loop and the finding the panel is titled by. */
export const episodeSubtitle = (e: Pick<CpmEventFrame, 'loop_id' | 'peak_diagnosis'>): string =>
  [e.loop_id, e.peak_diagnosis ? diagnosisLabel(e.peak_diagnosis) : ''].filter(Boolean).join(' · ');
