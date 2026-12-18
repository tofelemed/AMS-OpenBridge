/**
 * CHG-333 (loop types Phase 6B round 1, plan 5.2 "Loop Explorer: device chips per signal"): which Signals-tab rows carry a
 * device line. Only a loop with at least one device linked now gains anything (a loop with none looks as before). Then a
 * PV, VP or OP row shows its linked device(s); the row the Loop Registry links a device to (PV always; VP when the loop
 * maps one, otherwise OP - the registry form's rule) says "No device" when none is linked; every other row shows nothing.
 */
import type { SignalDevice } from '../../../hooks/useLoopRelations';

export const DEVICE_ROLES = ['PV', 'VP', 'OP'] as const;

/** The devices of one row: a list (empty = "No device"), or null for no device line at all. */
export function deviceCellFor(role: string, tags: Record<string, string>, bySignal: Map<string, SignalDevice[]>): SignalDevice[] | null {
  if (bySignal.size === 0) return null;
  const r = role.toUpperCase();
  if (!(DEVICE_ROLES as readonly string[]).includes(r)) return null;
  const linked = bySignal.get(r) ?? [];
  if (linked.length > 0) return linked;
  const vpMapped = !!tags.VP;
  const expected = r === 'PV' || (r === 'VP' && vpMapped) || (r === 'OP' && !vpMapped);
  return expected ? [] : null;
}
