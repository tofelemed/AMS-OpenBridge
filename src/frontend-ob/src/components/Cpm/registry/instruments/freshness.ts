/**
 * CHG-439 (loop types R02 SME fixes, workstream C H8 / H10, screens UI-2): a device's last report and the exact diagnostic, for
 * the Instruments list, the device's page and the state chip's tooltip. cplm-api CHG-412 adds when the device last reported a
 * real state (lastObservedAt), how freshness is known (CHANGE_ONLY: the device sends only on a change, no heartbeat) and the age
 * at the read; CHG-411 keeps the diagnostic as the device sent it, said "code (category): text" and never reworded. An older
 * cplm-api without the fields shows nothing new.
 */
import type { InstrumentHealth } from '../../../../api/cpm/instruments';
import type { InstrumentHealthR02 } from '../../../../api/cpm/looptypeSettings';
import { ageText } from '../../ageText';

export const CHANGES_ONLY = 'Changes only';
export const CHANGES_ONLY_HELP = 'The device sends a message only when its state changes, so a long time since its last report does not mean it stopped reporting.';

const r02 = (h: InstrumentHealth | null | undefined): InstrumentHealthR02 | null => (h ?? null) as InstrumentHealthR02 | null;

/** Whether the list's answer carries the R02 freshness fields at all (an older cplm-api leaves them out). */
export const hasFreshness = (h: InstrumentHealth | null | undefined): boolean => {
  const x = r02(h);
  return !!x && ('lastObservedAt' in x || 'freshnessBasis' in x);
};

/** When the device last reported a real state; null when unknown. */
export const lastReportAt = (h: InstrumentHealth | null | undefined): string | null => r02(h)?.lastObservedAt ?? null;

/** "3 h ago" from the report time (the read's own age when the time cannot be read); '' when unknown. */
export function reportAge(h: InstrumentHealth | null | undefined, now: number = Date.now()): string {
  const at = lastReportAt(h);
  const t = at ? new Date(at).getTime() : NaN;
  if (Number.isFinite(t)) return ageText(Math.max(0, now - t));
  const s = r02(h)?.observationAgeSeconds;
  return typeof s === 'number' && Number.isFinite(s) ? ageText(s * 1000) : '';
}

/** "Changes only" for a device that sends only on a change; null otherwise (from file is said beside the state already). */
export const freshnessWord = (h: InstrumentHealth | null | undefined): string | null =>
  (r02(h)?.freshnessBasis === 'CHANGE_ONLY' ? CHANGES_ONLY : null);

/** The device's exact diagnostic while its state is not OK, "code (category): text"; null when there is none. */
export function diagnosticText(h: InstrumentHealth | null | undefined): string | null {
  if (!h?.state || h.state === 'OK') return null;
  const code = h.faultCode?.trim();
  const text = h.faultDescription?.trim();
  if (!code && !text) return null;
  const head = code ? `${code} (${h.state})` : `(${h.state})`;
  return text ? `${head}: ${text}` : head;
}
