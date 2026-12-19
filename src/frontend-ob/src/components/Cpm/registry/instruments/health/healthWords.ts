/**
 * CHG-339 (loop types Phase 6B round 1, H2 design section 6): the words and the pure rules of the device-health screens of the
 * Instruments tab - the watch-only switch (site and units), its 14-day guard, and the "what health would change" list. The
 * addresses keep the Instruments tab's own query (tab, dq, dstate, ...) so "‹ Instruments" returns to the same list; the
 * sub-pages' own filters carry an `h` prefix so they never touch the tab's keys or the header's plant scope (site / area / unit).
 */
import type { HealthEffectItem, HealthEffectQuery, HealthMode } from '../../../../../api/cpm/looptypes';
import { registryHref } from '../../../cpaHref';

// ── the switch ───────────────────────────────────────────────────────────────

export const MODE_WORD: Record<HealthMode, string> = { WATCH: 'Watch only', ENFORCE: 'Use in results' };
export const MODE_HELP: Record<HealthMode, string> = {
  WATCH: 'Device health is shown and recorded; results are not changed.',
  ENFORCE: 'A device fault changes the loop’s result (no result, limited, or a note).',
};
export const modeWord = (m: string | null | undefined): string => MODE_WORD[m as HealthMode] ?? '—';

/** A unit with no setting of its own follows the site. */
export const FOLLOW_SITE = 'Follows the site';

/** How long a unit or the site must be watched before health may change results without a confirmation. */
export const SHORT_WATCH_DAYS = 14;

/** "9 days", "1 day", "Less than a day"; null = nothing linked yet, so nothing has been watched. */
export function watchedWord(days: number | null | undefined): string {
  if (days === null || days === undefined || !Number.isFinite(days)) return 'Not watched yet';
  if (days < 1) return 'Less than a day';
  const d = Math.floor(days);
  return `${d} day${d === 1 ? '' : 's'}`;
}

/** Switching to "Use in results" after a watch shorter than 14 days (or none) needs the shorter-watch confirmation. */
export const needsShortWatchAck = (mode: HealthMode | null, watchDays: number | null | undefined): boolean =>
  mode === 'ENFORCE' && (watchDays === null || watchDays === undefined || watchDays < SHORT_WATCH_DAYS);

/** Who may switch: Admin / SuperAdmin (the same rule as structures, owner decision O-1). */
export const ONLY_ADMINS = 'Only an Admin or SuperAdmin can change this';

/** A history row's "from → to" in words; null on a unit is "follows the site". */
export const historyModeWord = (m: string | null | undefined, unit: boolean): string =>
  m ? modeWord(m) : unit ? FOLLOW_SITE : MODE_WORD.WATCH;

// ── the effects list ─────────────────────────────────────────────────────────

export type AppliedFilter = '' | 'yes' | 'no';
export const PERIODS = [['1d', 'Last 24 hours', 1], ['7d', 'Last 7 days', 7], ['30d', 'Last 30 days', 30], ['90d', 'Last 90 days', 90]] as const;
export type Period = typeof PERIODS[number][0];
export const parsePeriod = (v: string | null | undefined): Period => (PERIODS.find(p => p[0] === v)?.[0] ?? '7d');
export const periodWord = (p: Period): string => PERIODS.find(x => x[0] === p)![1];

/** The start of a period, rounded down to the minute so the read's key stays the same while the page is open. */
export function periodFrom(p: Period, now = Date.now()): string {
  const days = PERIODS.find(x => x[0] === p)![2];
  const t = Math.floor((now - days * 86_400_000) / 60_000) * 60_000;
  return new Date(t).toISOString();
}

/** The effects sub-page's own filters, in the address. */
// CHG-379: hsite / harea carry the Overview's plant scope when its device-health KPI opens this list (same rows as its count)
export const EFFECT_DEFAULTS = { hunit: '', hloop: '', happlied: '', hperiod: '7d', heffect: '', hpage: '1', hsite: '', harea: '' };
export type EffectParams = typeof EFFECT_DEFAULTS;
const OWN_KEYS = Object.keys(EFFECT_DEFAULTS);

export const PAGE_SIZE = 50;
/** The server has no effect filter: with one chosen, the newest rows are read at once and filtered here. */
export const EFFECT_SCAN = 1000;

/** The read for the list: server paging without an effect filter, one large read with it. */
export function effectQuery(p: EffectParams, from: string): HealthEffectQuery {
  const page = Math.max(1, Number(p.hpage) || 1);
  return {
    unit: p.hunit || undefined,
    site: p.hsite || undefined,
    area: p.harea || undefined,
    loopId: p.hloop.trim() || undefined,
    applied: p.happlied === 'yes' ? true : p.happlied === 'no' ? false : undefined,
    from,
    limit: p.heffect ? EFFECT_SCAN : PAGE_SIZE,
    offset: p.heffect ? 0 : (page - 1) * PAGE_SIZE,
  };
}

/** The rows of the page shown, and how many pages, for either kind of read. */
export function effectRows(items: HealthEffectItem[], total: number, p: EffectParams): { rows: HealthEffectItem[]; pageCount: number; page: number } {
  const page = Math.max(1, Number(p.hpage) || 1);
  if (!p.heffect) return { rows: items, pageCount: Math.max(1, Math.ceil(total / PAGE_SIZE)), page };
  const hit = items.filter(i => i.effects.includes(p.heffect));
  const pageCount = Math.max(1, Math.ceil(hit.length / PAGE_SIZE));
  const current = Math.min(page, pageCount);
  return { rows: hit.slice((current - 1) * PAGE_SIZE, current * PAGE_SIZE), pageCount, page: current };
}

// ── addresses ────────────────────────────────────────────────────────────────

/** The current query without the sub-pages' own keys (and without the old `loop`, as registryUrl does). */
function tabQuery(current: URLSearchParams | string): string {
  const q = new URLSearchParams(current);
  for (const k of [...OWN_KEYS, 'loop']) q.delete(k);
  const s = q.toString();
  return s ? `?${s}` : '';
}

/** The Instruments tab at the address it was left from. */
export const instrumentsHref = (current: URLSearchParams | string): string => {
  const q = new URLSearchParams(tabQuery(current));
  q.set('tab', 'instruments');
  return `${registryHref()}?${q}`;
};
/** The device-health settings page, keeping the tab's address. */
export const healthModeHref = (current: URLSearchParams | string): string => `${registryHref()}/instruments/health${tabQuery(current)}`;
/** The "what health would change" page, keeping the tab's address; `own` sets its filters (e.g. a unit). */
export function healthEffectsHref(current: URLSearchParams | string, own: Partial<EffectParams> = {}): string {
  const q = new URLSearchParams(tabQuery(current));
  for (const [k, v] of Object.entries(own)) if (v && v !== EFFECT_DEFAULTS[k as keyof EffectParams]) q.set(k, v);
  const s = q.toString();
  return `${registryHref()}/instruments/health/effects${s ? `?${s}` : ''}`;
}

/** A missing endpoint (a cplm-api without the switch yet) reads as "not available", never as an error banner. */
export const isMissing = (error: unknown): boolean => (error as { status?: unknown } | null)?.status === 404;
