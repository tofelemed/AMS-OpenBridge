/**
 * CHG-313 (loop types Phase 6A): the dates the structure and instrument screens show and send, in the site zone. A day reads
 * "18 Dec 2026", a moment "17 Dec · 21:05" (the app's fmtWhen). A date picked in a form is sent as the start of that day, and
 * today as "now" (null), so a site ahead of UTC never sends a time the server calls the future.
 */
import { siteZone } from '../../../../cpa/siteTime';

export { fmtWhen } from '../../blocks/whenText';

const valid = (ts: string | null | undefined): Date | null => {
  if (!ts) return null;
  const d = new Date(ts);
  return Number.isNaN(d.getTime()) ? null : d;
};

/** "18 Dec 2026"; a missing time reads "—". */
export function fmtDay(ts: string | null | undefined): string {
  const d = valid(ts);
  if (!d) return '—';
  return new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', year: 'numeric', timeZone: siteZone() }).format(d);
}

/** Today in the site zone as a date input's value ("2026-12-18"). */
export function todayInput(now: Date = new Date()): string {
  const parts = new Intl.DateTimeFormat('en-CA', { year: 'numeric', month: '2-digit', day: '2-digit', timeZone: siteZone() }).formatToParts(now);
  const p = (t: string) => parts.find(x => x.type === t)?.value ?? '';
  return `${p('year')}-${p('month')}-${p('day')}`;
}

/** A date input's value as the time to send: null for today (the server takes now), else that day at 00:00 UTC. */
export function dayToSend(day: string, now: Date = new Date()): string | null {
  if (!day || day >= todayInput(now)) return null;
  return `${day}T00:00:00Z`;
}
